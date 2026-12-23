namespace Moltaro.Lattice.Engine.Writes;

// The recovery of one call of DurableStore after the store failed: one deadline, the storage recovery wait,
// counted from the first failure and not extended by a later one, and the pause before the next confirmation
// of the leadership, doubled after each confirmation that failed. Used by one call, under the turn of the
// session (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends").
internal sealed class StoreRecovery(TimeSpan wait, TimeProvider time) : IDisposable
{
    // The first pause and the longest. The longest bounds how late a store that has come back is noticed; a
    // shorter one only adds attempts.
    private static readonly TimeSpan FirstPause = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LastPause = TimeSpan.FromSeconds(1);

    private CancellationTokenSource? _deadline;
    private TimeSpan _pause;

    // Cancelled once the wait has passed; never cancelled before the first failure. Armed once, it reads no clock when it
    // ends, so on the system clock it may end up to a millisecond early.
    public CancellationToken Deadline => _deadline?.Token ?? CancellationToken.None;

    // At a failure: starts the deadline, at the first one only.
    public CancellationToken Begin() => (_deadline ??= new CancellationTokenSource(wait, time)).Token;

    // The pause before the next confirmation, none before the first.
    public TimeSpan NextPause()
    {
        var pause = _pause;
        _pause = pause == TimeSpan.Zero ? FirstPause : TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, LastPause.Ticks));
        return pause;
    }

    public void Dispose() => _deadline?.Dispose();
}
