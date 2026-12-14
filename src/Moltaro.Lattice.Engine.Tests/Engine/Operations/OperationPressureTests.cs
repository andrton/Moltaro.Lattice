using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Operations;

public sealed class OperationPressureTests
{
    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task At_a_full_budget_independent_deletes_keep_their_own_results_and_wait_for_space_in_order()
    {
        var time = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        var captured = new List<LatticeOperationId>();
        await using var node = await OpenAsync(time, captured.Add, allocator: allocator);
        var items = node.Set<PieceSchema.Piece>();
        await items.InsertAsync(PieceSchema.Of(1, 8));
        await items.InsertAsync(PieceSchema.Of(2, 8));
        await items.ReplaceAsync(PieceSchema.Of(1, 9));
        node.DrainRetired();
        using var holder = LeaveAbout(node, 0, out _);
        var present = await items.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        Assert.True(present.Changed);
        node.DrainRetired();
        var first = await items.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        Assert.False(first.Changed);
        var second = await items.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        Assert.NotEqual(first.OperationId, second.OperationId);
        Assert.NotEqual(first.Position, second.Position);

        using var cancel = new CancellationTokenSource();
        var waiting = await FillUntilWaitingAsync(items, cancel.Token);
        var atCapacity = node.Position;
        var issued = captured.Count;
        var next = items.DeleteAsync(2L, cancel.Token).AsTask();
        Assert.False(next.IsCompleted);
        Assert.Equal(issued, captured.Count);
        Assert.Equal(first, await items.DeleteAsync(1L, LatticeSession.ForRetry(first.OperationId)).AsTask().WaitAsync(Bound));
        Assert.Equal(present, await items.DeleteAsync(1L, LatticeSession.ForRetry(present.OperationId)).AsTask().WaitAsync(Bound));
        Assert.Equal(second, (await node.GetOperationStatusAsync(second.OperationId)).Result);
        Assert.Equal(atCapacity, node.Position);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.WaitAsync(Bound));
        Assert.NotNull(items.Get(2L));
        Assert.Equal(atCapacity, node.Position);

        var earlier = items.DeleteAsync(2L).AsTask();
        var later = items.DeleteAsync(2L).AsTask();
        Assert.False(earlier.IsCompleted);
        Assert.False(later.IsCompleted);
        time.Advance(TimeSpan.FromMinutes(15));
        time.DeliverDueTimers();
        Assert.True((await earlier.WaitAsync(Bound)).Changed);
        Assert.False((await later.WaitAsync(Bound)).Changed);
        Assert.Equal(issued + 2, captured.Count);
        await ExpectExpiredAsync(node, first.OperationId, 1L);
        node.ResetBudgetPeak();
        ExpectAtRest(node, allocator);
    }

    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_delete_still_waiting_for_a_receipt_at_its_deadline_does_not_execute_later(int ticks)
    {
        var time = new ControlledTime();
        var timeout = TimeSpan.FromSeconds(5);
        await using var node = await OpenAsync(time, timeout: timeout);
        var items = node.Set<PieceSchema.Piece>();
        using var holder = LeaveAbout(node, 0, out _);
        var waiting = await FillUntilWaitingAsync(items, CancellationToken.None);
        var atCapacity = node.Position;
        time.Advance(timeout + TimeSpan.FromTicks(ticks));
        time.DeliverDueTimers();
        if (ticks < 0)
        {
            Assert.False(waiting.IsCompleted);
            time.Advance(TimeSpan.FromTicks(1));
            time.DeliverDueTimers();
        }

        var failure = await Assert.ThrowsAsync<LatticeException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        time.Advance(TimeSpan.FromMinutes(15));
        time.DeliverDueTimers();
        Assert.True(node.TryRunMaintenanceTurn());
        Assert.Equal(atCapacity, node.Position);
        Assert.Equal(0, node.Counters.QueuedWrites);
    }

    // Nothing else runs in this MemoryOnly master. Every absent delete completes
    // synchronously until the last charged place for a retained result is taken.
    private static async Task<Task<LatticeWriteResult>> FillUntilWaitingAsync(ILatticeSet<PieceSchema.Piece> items, CancellationToken token)
    {
        for (var call = 0; call < 4096; call++)
        {
            var attempt = items.DeleteAsync(1L, token);
            if (!attempt.IsCompleted)
            {
                return attempt.AsTask();
            }

            Assert.False((await attempt).Changed);
        }

        throw new InvalidOperationException("The repeatable absent deletes never reached the full receipt budget.");
    }
}
