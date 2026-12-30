using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A write through a child carries an ID of the generation the child holds, and the master admits it after that
// generation has closed while the generation's window lasts: until its start plus the retention it began with
// (docs/design/operation-retry-protocol.md). Each test holds the write on the child once it has its ID, before it is
// sent, and moves the master's operation clock meanwhile; the first generation starts when the master opens.
public sealed class ForwardedWindowTests
{
    private static readonly TimeSpan Retention = new LatticeDatabaseOptions().OperationRetention;

    [Theory]
    [InlineData(false, -1)]
    [InlineData(false, 0)]
    [InlineData(true, -1)]
    [InlineData(true, 0)]
    public async Task A_forwarded_write_that_reaches_the_master_after_its_generation_closed_is_executed_once_within_the_window_and_refused_as_expired_at_its_end(bool durable, int ticks)
    {
        var store = durable ? new ControlledProvider() : null;
        await using var nodes = await ForwardingNodes.OpenAsync(store: store);
        using var held = new HeldEngineCallback();
        nodes.AtNextChildAdmission(held.Hold);
        var forwarded = Task.Run(() => nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask());
        await held.ReachedAsync(forwarded);
        var id = nodes.LastOperation;

        nodes.Time.Advance(Retention + TimeSpan.FromTicks(ticks));
        var pieces = nodes.Master.Set<PieceSchema.Piece>();
        var fresh = await pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask().WaitAsync(Bound);
        Assert.NotEqual(id.Generation, fresh.OperationId.Generation);
        held.Release();

        if (ticks < 0)
        {
            var result = await forwarded.WaitAsync(Bound);
            Assert.Equal(id, result.OperationId);
            Assert.True(result.Changed);
            Assert.Equal(result.Position, nodes.Master.Position);
            Assert.NotNull(pieces.Get(1L));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<LatticeException>(() => forwarded.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.OperationExpired, failure.Error);
            Assert.Null(failure.CommittedPosition);
            Assert.Equal(fresh.Position, nodes.Master.Position);
            Assert.Null(pieces.Get(1L));
        }
    }

    // The repeat is the same request under the original's ID, submitted on the master. Its receipt expires a
    // retention after its admission; a MemoryOnly master removes it at a turn of its maintenance, a durable one at a
    // retirement after a commit has moved its floor past the window.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_original_held_in_flight_while_a_repeat_of_its_id_executes_expires_and_is_removed_is_refused_as_expired_and_the_write_was_executed_once(bool durable)
    {
        var store = durable ? new ControlledProvider() : null;
        await using var nodes = await ForwardingNodes.OpenAsync(store: store);
        using var held = new HeldEngineCallback();
        nodes.AtNextChildAdmission(held.Hold);
        var original = Task.Run(() => nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask());
        await held.ReachedAsync(original);
        var id = nodes.LastOperation;
        var pieces = nodes.Master.Set<PieceSchema.Piece>();
        var repeat = await pieces.InsertAsync(PieceSchema.Of(1, 8), id).AsTask().WaitAsync(Bound);
        Assert.Equal(id, repeat.OperationId);

        nodes.Time.Advance(Retention + (3 * WriteCoordinator.GenerationDuration));
        var later = await pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask().WaitAsync(Bound);
        if (store is null)
        {
            MaintenanceStep.RunTurn(nodes.Master);
        }
        else
        {
            Assert.True(await nodes.Master.RetireReceiptsAsync().WaitAsync(Bound) > 0);
            Assert.False(store.Receipts.ContainsKey(id));
        }

        Assert.Equal(LatticeOperationStateEnum.Expired, (await nodes.Master.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
        held.Release();

        var failure = await Assert.ThrowsAsync<LatticeException>(() => original.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.OperationExpired, failure.Error);
        Assert.Null(failure.CommittedPosition);
        Assert.Equal(later.Position, nodes.Master.Position);
        Assert.NotNull(pieces.Get(1L));
        if (store is not null)
        {
            Assert.Single(store.Journal, entry => entry.OperationId == id);
        }
    }

    // The repeat's commit is held past the expiry its receipt would have. The status request the child sends after
    // the original follows it on the connection, so its reply comes once the master has admitted the original.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_original_held_in_flight_that_arrives_while_a_repeat_of_its_id_is_active_past_the_retention_joins_it(bool durable)
    {
        var storage = durable ? null : new HeldPersistence();
        var store = durable ? new ControlledProvider() : null;
        await using var nodes = await ForwardingNodes.OpenAsync(persistence: storage, store: store);
        using var held = new HeldEngineCallback();
        using var commit = new HeldEngineCallback();
        try
        {
            nodes.AtNextChildAdmission(held.Hold);
            var original = Task.Run(() => nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask());
            await held.ReachedAsync(original);
            var id = nodes.LastOperation;
            var pieces = nodes.Master.Set<PieceSchema.Piece>();
            if (store is not null)
            {
                store.Committing = _ => commit.HoldAsync();
            }

            var repeat = pieces.InsertAsync(PieceSchema.Of(1, 8), id).AsTask();
            if (storage is not null)
            {
                await storage.NextAsync();
            }
            else
            {
                await commit.ReachedAsync(repeat);
            }

            nodes.Time.Advance(Retention);
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            nodes.AtNextRequestFrame(arrived.SetResult);
            held.Release();
            await arrived.Task.WaitAsync(Bound);
            await nodes.Child.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
            Assert.False(repeat.IsCompleted);

            storage?.ReleaseAll();
            commit.Release();
            var result = await repeat.WaitAsync(Bound);
            Assert.Equal(result, await original.WaitAsync(Bound));
            Assert.Equal(result.Position, nodes.Master.Position);
            if (store is not null)
            {
                Assert.Equal(id, Assert.Single(Assert.Single(store.Commits)));
            }
            else
            {
                Assert.Equal(1, Assert.Single(storage!.Commits).Count);
            }
        }
        finally
        {
            storage?.ReleaseAll();
        }
    }
}
