using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission.Breaker;

// An admitted attempt never expires before its outcome: the store keeps the range of the generation of every active
// attempt (docs/design/operation-retry-protocol.md, "One durable transition"). In each probe a fresh write waits behind
// a held commit past the window of its generation, while an attempt of an older generation is active too: a repeat of
// an unused ID still within the window of a range a reopen left, or a repeat of an ID long expired, which the master
// refuses. The store keeps the range of the oldest active attempt; the probes ask whether it keeps the fresh write's.
public sealed class HeldPastWindowProbes
{
    private static readonly TimeSpan Longer = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan Shorter = TimeSpan.FromMinutes(1);

    // Past the shorter window of the fresh write's generation and two generations more, well within the longer one.
    private static readonly TimeSpan Held = TimeSpan.FromMinutes(4);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_of_the_newer_range_held_past_its_window_executes_once_also_while_an_attempt_of_the_older_range_is_active(bool older)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        LatticeOperationId first;
        await using (var opened = await OpenAsync(provider, time, retention: Longer, attempt: TimeSpan.FromHours(1),
            leadership: new ControlledTime()))
        {
            first = (await opened.Set("Piece").DeleteAsync(1L).AsTask().WaitAsync(Bound)).OperationId;
        }

        var ids = new List<LatticeOperationId>();
        var waitingForTurn = 0;
        await using var master = await OpenAsync(provider, time, ids.Add, Shorter, attempt: TimeSpan.FromHours(1),
            leadership: new ControlledTime(), waitingForTurn: () => Interlocked.Increment(ref waitingForTurn));
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var pieces = master.Set("Piece");
        var holding = pieces.DeleteAsync(2L).AsTask();
        await held.ReachedAsync(holding);
        provider.Committing = null;

        var unused = new LatticeOperationId(first.History, first.Generation, Guid.NewGuid());
        var repeat = older ? pieces.DeleteAsync(3L, unused).AsTask() : null;
        var fresh = pieces.DeleteAsync(4L).AsTask();
        Assert.Equal(2, ids.Count);
        Assert.NotEqual(first.Generation, ids[1].Generation);

        time.Advance(Held);
        time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => Volatile.Read(ref waitingForTurn) >= 2,
            "The rotation and the retirement did not wait for the turn of the store.");
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(ids[1]).AsTask().WaitAsync(Bound)).State);
        held.Release();

        Assert.Equal(ids[0], (await holding.WaitAsync(Bound)).OperationId);
        if (repeat is not null)
        {
            Assert.Equal(unused, (await repeat.WaitAsync(Bound)).OperationId);
            Assert.Single(provider.Journal, entry => entry.OperationId == unused);
        }

        var result = await fresh.WaitAsync(Bound);
        Assert.Equal(ids[1], result.OperationId);
        Assert.Single(provider.Journal, entry => entry.OperationId == ids[1]);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.GetLocalStatus().State);
    }

    // One retention, no reopen. The stale repeat arrives while the fresh write is held, and is refused as expired.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_held_past_its_window_executes_once_also_when_a_stale_repeat_is_refused_meanwhile(bool stale)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var ids = new List<LatticeOperationId>();
        var waitingForTurn = 0;
        await using var master = await OpenAsync(provider, time, ids.Add, Shorter, attempt: TimeSpan.FromHours(1),
            leadership: new ControlledTime(), waitingForTurn: () => Interlocked.Increment(ref waitingForTurn));
        var pieces = master.Set("Piece");
        var executed = await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound);

        // A write rotates the due generation first, so that the held commit is the next write's own.
        time.Advance(3 * Shorter);
        await pieces.DeleteAsync(5L).AsTask().WaitAsync(Bound);
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var holding = pieces.DeleteAsync(2L).AsTask();
        await held.ReachedAsync(holding);
        provider.Committing = null;
        var fresh = pieces.DeleteAsync(3L).AsTask();
        Assert.Equal(4, ids.Count);

        time.Advance(3 * Shorter);
        var repeat = stale ? pieces.DeleteAsync(1L, executed.OperationId).AsTask() : null;
        time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => Volatile.Read(ref waitingForTurn) >= 2,
            "The rotation and the retirement did not wait for the turn of the store.");
        held.Release();

        Assert.Equal(ids[2], (await holding.WaitAsync(Bound)).OperationId);
        if (repeat is not null)
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => repeat.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.OperationExpired, refused.Error);
        }

        var result = await fresh.WaitAsync(Bound);
        Assert.Equal(ids[3], result.OperationId);
        Assert.Single(provider.Journal, entry => entry.OperationId == ids[3]);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.GetLocalStatus().State);
    }
}
