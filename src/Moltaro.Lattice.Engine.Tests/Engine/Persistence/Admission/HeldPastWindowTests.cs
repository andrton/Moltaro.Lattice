using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission;

// An admitted write never expires before its outcome: the admission state keeps the generation of every active attempt
// (AdmissionState.Advance). A write waits behind a held commit until a tick before the end of its window, the end or
// past it, while the rotation, the retirement and an advance of the floor run, beside another active attempt whose
// generation lies below every range, in an earlier range, earlier in the same range or in a later range. The older
// range is the one a first master opened with a longer retention; a reopen with a shorter one starts the newer.
public sealed class HeldPastWindowTests
{
    private static readonly TimeSpan Older = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan Newer = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan Period = WriteCoordinator.GenerationDuration;

    [Theory]
    [InlineData("below every range", "a tick before")]
    [InlineData("below every range", "at")]
    [InlineData("below every range", "past")]
    [InlineData("earlier range", "a tick before")]
    [InlineData("earlier range", "at")]
    [InlineData("earlier range", "past")]
    [InlineData("same range", "a tick before")]
    [InlineData("same range", "at")]
    [InlineData("same range", "past")]
    [InlineData("later range", "a tick before")]
    [InlineData("later range", "at")]
    [InlineData("later range", "past")]
    public async Task A_held_write_executes_once_on_either_side_of_its_window_wherever_another_active_attempt_lies_and_the_master_never_faults(
        string other, string side)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var olderStart = time.GetUtcNow();
        LatticeOperationId older;
        await using (var opened = await OpenAsync(provider, time, retention: Older, attempt: TimeSpan.FromHours(1),
            leadership: new ControlledTime()))
        {
            older = (await opened.Set("Piece").DeleteAsync(1L).AsTask().WaitAsync(Bound)).OperationId;
        }

        if (other == "below every range")
        {
            time.Advance(Older + Period);
        }

        var ids = new List<LatticeOperationId>();
        var waitingForTurn = 0;
        await using var master = await OpenAsync(provider, time, ids.Add, Newer, attempt: TimeSpan.FromHours(1),
            leadership: new ControlledTime(), waitingForTurn: () => Interlocked.Increment(ref waitingForTurn));
        var pieces = master.Set("Piece");
        var newerStart = time.GetUtcNow();
        var sameRange = default(LatticeOperationId);
        if (other == "same range")
        {
            // A write of the first generation of the newer range; the held write's generation is the next one.
            sameRange = (await pieces.DeleteAsync(20L).AsTask().WaitAsync(Bound)).OperationId;
            time.Advance(Period);
            newerStart += Period;
        }

        using var blocking = new HeldEngineCallback();
        using var chaining = new HeldEngineCallback();
        provider.Committing = _ => blocking.HoldAsync();
        var blocker = pieces.DeleteAsync(10L).AsTask();
        await blocking.ReachedAsync(blocker);
        provider.Committing = null;

        var held = blocking;
        Task<LatticeWriteResult> write;
        Task<LatticeWriteResult> active;
        LatticeOperationId heldId = default;
        LatticeOperationId activeId;
        DateTimeOffset windowEnd;
        if (other == "later range")
        {
            // The write repeats an unused ID of the older range: its lookup admits it, and it then waits behind a write
            // of its entity whose commit is held. The other attempt is a new write of the newer range.
            var earlier = pieces.DeleteAsync(2L).AsTask();
            heldId = Unused(older);
            write = pieces.DeleteAsync(2L, heldId).AsTask();
            provider.Committing = _ => chaining.HoldAsync();
            blocking.Release();
            await chaining.ReachedAsync(earlier);
            provider.Committing = null;
            held = chaining;
            active = pieces.DeleteAsync(11L).AsTask();
            activeId = ids[^1];
            windowEnd = olderStart + Older;
        }
        else
        {
            activeId = Unused(other == "same range" ? sameRange : older);
            active = pieces.DeleteAsync(3L, activeId).AsTask();
            write = pieces.DeleteAsync(2L).AsTask();
            windowEnd = newerStart + Newer;
        }

        var offset = side switch
        {
            "a tick before" => -Tick,
            "at" => TimeSpan.Zero,
            _ => 3 * Period,
        };
        var turns = Volatile.Read(ref waitingForTurn);
        time.Advance(windowEnd + offset - time.GetUtcNow());
        time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => Volatile.Read(ref waitingForTurn) >= turns + 2,
            "The rotation and the retirement did not wait for the turn of the store.");
        held.Release();

        await blocker.WaitAsync(Bound);
        var result = await write.WaitAsync(Bound);
        Assert.Single(provider.Journal, entry => entry.OperationId == result.OperationId);
        if (heldId.IsValid)
        {
            Assert.Equal(heldId, result.OperationId);
        }

        if (other is "earlier range" or "later range")
        {
            Assert.Equal(activeId, (await active.WaitAsync(Bound)).OperationId);
            Assert.Single(provider.Journal, entry => entry.OperationId == activeId);
        }
        else
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => active.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.OperationExpired, refused.Error);
            Assert.DoesNotContain(provider.Journal, entry => entry.OperationId == activeId);
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.GetLocalStatus().State);
    }

    private static LatticeOperationId Unused(LatticeOperationId of) => new(of.History, of.Generation, Guid.NewGuid());
}
