using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Operations;

public sealed class OperationAdmissionTests
{
    [Fact]
    public async Task Matching_attempts_join_one_dispatch_and_cancelling_a_duplicate_only_ends_its_wait()
    {
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var node = await OpenAsync(new ControlledTime(), value => id = value, storage);
        try
        {
            var items = node.Set<PieceSchema.Piece>();
            var original = items.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            await storage.NextAsync();
            Assert.True(id.IsValid);
            Assert.Equal(LatticeOperationStateEnum.Pending, (await node.GetOperationStatusAsync(id)).State);

            var conflict = await Assert.ThrowsAsync<LatticeException>(() =>
                items.InsertAsync(PieceSchema.Of(1, 9), id).AsTask().WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.OperationConflict, conflict.Error);
            var duplicate = items.InsertAsync(PieceSchema.Of(1, 8), id).AsTask();
            using var cancel = new CancellationTokenSource();
            var cancelled = items.InsertAsync(PieceSchema.Of(1, 8), id, cancel.Token).AsTask();
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Bound));
            Assert.False(original.IsCompleted);
            Assert.False(duplicate.IsCompleted);

            storage.ReleaseAll();
            var result = await original.WaitAsync(Bound);
            Assert.Equal(result, await duplicate.WaitAsync(Bound));
            Assert.Equal(result, (await node.GetOperationStatusAsync(id)).Result);
            Assert.Equal(1, Assert.Single(storage.Commits).Count);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_duplicate_observes_its_deadline_even_when_timer_delivery_lags(int ticks)
    {
        var time = new ControlledTime();
        var timeout = TimeSpan.FromSeconds(5);
        var storage = new HeldPersistence();
        LatticeOperationId id = default;
        await using var node = await OpenAsync(time, value => id = value, storage, timeout: timeout);
        try
        {
            var items = node.Set("Piece");
            var original = items.DeleteAsync(1L).AsTask();
            await storage.NextAsync();
            var duplicate = items.DeleteAsync(1L, id).AsTask();
            Assert.False(duplicate.IsCompleted);
            time.Advance(timeout + TimeSpan.FromTicks(ticks));
            storage.ReleaseAll();
            var result = await original.WaitAsync(Bound);
            if (ticks < 0)
            {
                Assert.Equal(result, await duplicate.WaitAsync(Bound));
            }
            else
            {
                var failure = await Assert.ThrowsAsync<LatticeException>(() => duplicate.WaitAsync(Bound));
                Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
                Assert.Equal(id, failure.OperationId);
            }

            Assert.Equal(result, (await node.GetOperationStatusAsync(id)).Result);
            Assert.Equal(1, Assert.Single(storage.Commits).Count);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task A_dispatch_held_past_the_retention_is_joined_by_a_repeat_and_a_prepared_write_behind_it_is_executed_once()
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        var ids = new List<LatticeOperationId>();
        await using var node = await OpenAsync(time, ids.Add, storage);
        try
        {
            var items = node.Set("Piece");
            var original = items.DeleteAsync(1L).AsTask();
            await storage.NextAsync();
            var prepared = items.DeleteAsync(2L).AsTask();
            Assert.Equal(2, node.Counters.QueuedWrites);
            time.Advance(TimeSpan.FromMinutes(15));
            Assert.True(node.TryRunMaintenanceTurn());
            Assert.Equal(LatticeOperationStateEnum.Pending, (await node.GetOperationStatusAsync(ids[0])).State);
            Assert.Equal(LatticeOperationStateEnum.Pending, (await node.GetOperationStatusAsync(ids[1])).State);
            var repeat = items.DeleteAsync(1L, ids[0]).AsTask();
            Assert.False(original.IsCompleted);
            Assert.False(repeat.IsCompleted);
            storage.ReleaseAll();
            var result = await original.WaitAsync(Bound);
            Assert.Equal(ids[0], result.OperationId);
            Assert.False(result.Changed);
            Assert.Equal(result, await repeat.WaitAsync(Bound));
            var executed = await prepared.WaitAsync(Bound);
            Assert.Equal(ids[1], executed.OperationId);
            Assert.Equal(executed.Position, node.Position);
            Assert.Equal([1, 1], storage.Commits.Select(commit => commit.Count));
            Assert.True(node.TryRunMaintenanceTurn());
            await ExpectExpiredAsync(node, ids[0], 1L);
            await ExpectExpiredAsync(node, ids[1], 2L);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }
}
