namespace Moltaro.Lattice.Engine.Locks;

// A handle represents one grant, even when a caller owns several shared
// grants of the same name. The manager's gate protects pending disposal.
internal sealed class LockHandle(AdvisoryLocks owner, string name, LatticeLockModeEnum mode) : ILatticeLockHandle
{
    private readonly CancellationTokenSource _lost = new();

    public string Name { get; } = name;
    public LatticeLockModeEnum Mode { get; } = mode;
    public CancellationToken LockLostToken => _lost.Token;

    public TaskCompletionSource? Releasing { get; set; }

    public ValueTask DisposeAsync() => owner.Release(this);

    // CancelAsync marks loss immediately but dispatches callbacks asynchronously.
    // A throwing callback cannot prevent the database from closing other grants.
    public async Task SignalLossAsync() =>
        await _lost.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
}
