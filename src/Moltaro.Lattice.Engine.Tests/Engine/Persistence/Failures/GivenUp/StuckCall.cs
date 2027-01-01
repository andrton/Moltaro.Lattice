namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A call to the store that does not return, whatever its token says, until the test ends it: a hook of ControlledProvider
// waits in it. With ignoresToken false it ends by its token, as the provider owes it for a call to which nothing is lent.
// StalledMaster makes it, and ends it before it closes the master.
internal sealed class StuckCall(string name, bool ignoresToken, BlockedThreadEnum blocks)
{
    private readonly TaskCompletionSource<CancellationToken> _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // What waits for the end goes on inside Return and Fail, on the thread that ends the call (StalledMaster.RefuseAsync).
    private readonly TaskCompletionSource _ended = new();

    public string Name => name;
    public bool HasBegun => _begun.Task.IsCompleted;

    // After so many attempts at the most the engine waits for the call no longer. The second is for a provider that ignores the
    // token. Passed for one that obeys, it could end the wait before the token has reached the provider.
    public int MostAttempts => ignoresToken ? 2 : 1;

    public async Task HoldAsync(CancellationToken cancellationToken)
    {
        await using var callback = blocks == BlockedThreadEnum.Canceller ? cancellationToken.Register(Block) : default;
        _begun.TrySetResult(cancellationToken);
        if (blocks == BlockedThreadEnum.Caller)
        {
            Block();
        }

        await _ended.Task.WaitAsync(ignoresToken ? CancellationToken.None : cancellationToken);
    }

    // The token of the call, once it has begun.
    public async Task<CancellationToken> BegunAsync()
    {
        await Eventually.HoldsAsync(() => HasBegun, $"The engine did not make the call: {name}.");
        return await _begun.Task;
    }

    // Until the call holds the thread that it blocks.
    public Task BlockedAsync() => Eventually.HoldsAsync(() => _blocked.Task.IsCompleted, $"The call blocked no thread: {name}.");

    // The provider goes on with the call and answers as the store does then.
    public void Return() => _ended.TrySetResult();

    public void Fail(Exception failure) => _ended.TrySetException(failure);

    // For longer than a test waits for anything, so that an engine that waits for this thread fails the test first.
    private void Block()
    {
        _blocked.TrySetResult();
        Task.WaitAny([_ended.Task], 2 * TestWait.Bound);
    }
}
