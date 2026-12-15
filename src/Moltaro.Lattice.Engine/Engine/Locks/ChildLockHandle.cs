namespace Moltaro.Lattice.Engine.Locks;

// Only the first disposal sends a release. A detached handle cannot keep
// the old connection, its subscriptions or other handles alive.
internal sealed class ChildLockHandle(ChildLockConnection owner, ulong id, string name, LatticeLockModeEnum mode)
    : ILatticeLockHandle
{
    private ChildLockConnection? _owner = owner;
    private readonly CancellationTokenSource _lost = new();
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Name { get; } = name;
    public LatticeLockModeEnum Mode { get; } = mode;
    public CancellationToken LockLostToken => _lost.Token;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _owner, null) is { } connection)
        {
            _ = connection.ReleaseAsync(id);
        }

        return new ValueTask(_released.Task);
    }

    public void Released() => _released.TrySetResult();

    public void Lose()
    {
        Interlocked.Exchange(ref _owner, null);
        _ = SignalLossAsync();
        Released();
    }

    private async Task SignalLossAsync() =>
        await _lost.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
}
