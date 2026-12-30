using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission;

// A durable master's write that waits longer than the retention, admitted or for its slot, is executed: an admitted
// attempt never expires before its outcome, and a write gets its ID only once it has its slot
// (docs/design/operation-retry-protocol.md). The store's attempts get an hour, so that none ends while the clock moves.
public sealed class DurableRetentionTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan PastTheRetention = Retention + WriteCoordinator.GenerationDuration;

    // The master's own work, the rotation and the retirement, comes due while the first commit is held and waits for
    // the turn of the store, which passes in order: the retirement runs before the group of the queued write. The check
    // of the leadership is on a clock of its own that does not move, so only those two wait for the turn.
    [Fact]
    public async Task An_admitted_write_held_before_its_group_past_the_retention_is_unknown_while_held_and_then_executed_once()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var ids = new List<LatticeOperationId>();
        var waitingForTurn = 0;
        await using var master = await OpenAsync(provider, time, ids.Add, Retention, attempt: TimeSpan.FromHours(1),
            leadership: new ControlledTime(), waitingForTurn: () => Interlocked.Increment(ref waitingForTurn));
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var pieces = master.Set("Piece");
        var first = pieces.DeleteAsync(1L).AsTask();
        await held.ReachedAsync(first);
        provider.Committing = null;
        var queued = pieces.DeleteAsync(2L).AsTask();
        Assert.Equal(2, ids.Count);

        time.Advance(PastTheRetention);
        time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => Volatile.Read(ref waitingForTurn) == 2,
            "The rotation and the retirement did not wait for the turn of the store.");
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(ids[1]).AsTask().WaitAsync(Bound)).State);
        var repeat = pieces.DeleteAsync(2L, ids[1]).AsTask();
        Assert.False(queued.IsCompleted);
        Assert.False(repeat.IsCompleted, "The repeat did not join the write held before its group.");
        held.Release();

        Assert.Equal(ids[0], (await first.WaitAsync(Bound)).OperationId);
        var result = await queued.WaitAsync(Bound);
        Assert.Equal(ids[1], result.OperationId);
        Assert.Equal(result, await repeat.WaitAsync(Bound));
        Assert.Single(provider.Journal, entry => entry.OperationId == ids[1]);
        Assert.Equal(2, provider.Journal.Count);
    }

    [Fact]
    public async Task A_direct_write_that_waits_for_its_slot_longer_than_the_retention_is_given_its_id_at_the_slot_and_executed_once()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, time, ids.Add, Retention, attempt: TimeSpan.FromHours(1));
        using var held = new HeldEngineCallback();
        var writes = await FillAsync(master, provider, held);
        var later = master.Set("Piece").DeleteAsync(100L).AsTask();
        Assert.Equal(CommitGroup.MaxOperations, ids.Count);

        time.Advance(PastTheRetention);
        Assert.Equal(CommitGroup.MaxOperations, ids.Count);
        Assert.False(later.IsCompleted);
        held.Release();

        await Task.WhenAll(writes).WaitAsync(Bound);
        var result = await later.WaitAsync(Bound);
        Assert.Equal(CommitGroup.MaxOperations + 1, ids.Count);
        Assert.Equal(ids[^1], result.OperationId);
        Assert.Single(provider.Journal, entry => entry.OperationId == result.OperationId);
        Assert.Equal(CommitGroup.MaxOperations + 1, provider.Journal.Count);
    }
}
