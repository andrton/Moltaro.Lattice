using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// Holds a synchronous or asynchronous engine callback at an ordering boundary.
// Tests release it even when an assertion fails and can check that the safety
// bound did not let it continue while they observed a concurrent operation.
internal sealed class HeldEngineCallback : IDisposable
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _hasContinued;

    public bool HasContinued => Volatile.Read(ref _hasContinued);

    public void Hold()
    {
        _reached.TrySetResult();
        _released.Task.Wait(Bound);
        Volatile.Write(ref _hasContinued, true);
    }

    // An asynchronous operation can start inline on its caller's thread.
    // Yield that thread so the caller can make progress during the hold.
    public async Task HoldAsync()
    {
        _reached.TrySetResult();
        try
        {
            await _released.Task.WaitAsync(Bound);
        }
        finally
        {
            Volatile.Write(ref _hasContinued, true);
        }
    }

    public Task ReachedAsync() => _reached.Task.WaitAsync(Bound);

    public async Task ReachedAsync(Task operation)
    {
        var first = await Task.WhenAny(_reached.Task, operation).WaitAsync(Bound);

        if (first == operation)
        {
            await operation;
            Assert.Fail("The operation ended before it reached the held callback.");
        }
    }

    public void Release() => _released.TrySetResult();

    public void Dispose() => Release();
}
