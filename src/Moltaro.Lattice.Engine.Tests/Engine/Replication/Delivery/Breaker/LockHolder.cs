using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.Breaker;

// A thread that holds the lock, as a write does while it executes, until the test lets it go; then it runs the
// action given under the lock, as the publication of that write.
internal sealed class LockHolder : IAsyncDisposable
{
    private readonly ManualResetEventSlim _entered = new();

    private readonly ManualResetEventSlim _release = new();

    private readonly Task _holding;

    private Action _publication = () => { };

    public LockHolder(Lock writes)
    {
        _holding = OwnThread.Run(() =>
        {
            lock (writes)
            {
                _entered.Set();
                _release.Wait(Bound);
                _publication();
            }
        });
        Assert.True(_entered.Wait(Bound), "The holder did not take the lock.");
    }

    public async Task ReleaseAsync(Action publication)
    {
        _publication = publication;
        _release.Set();
        await _holding.WaitAsync(Bound);
    }

    public async ValueTask DisposeAsync()
    {
        _release.Set();
        await _holding.WaitAsync(Bound);
        _entered.Dispose();
        _release.Dispose();
    }
}
