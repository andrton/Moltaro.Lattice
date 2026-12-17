using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// The lock of the writes of a master, held by a thread of its own from Start until Dispose, so that a test
// can await while the engine waits for the lock.
internal sealed class HeldWrites : IDisposable
{
    private readonly ManualResetEventSlim _release = new();

    private readonly Thread _thread;

    private HeldWrites(Lock writes, ManualResetEventSlim held)
    {
        _thread = new Thread(() =>
        {
            lock (writes)
            {
                held.Set();
                _release.Wait();
            }
        })
        {
            IsBackground = true,
            Name = "Held writes",
        };
    }

    public static HeldWrites Start(Lock writes)
    {
        using var held = new ManualResetEventSlim();
        var writesHeld = new HeldWrites(writes, held);

        writesHeld._thread.Start();
        if (!held.Wait(Bound))
        {
            throw new TimeoutException("The lock of the writes was not taken within the bound.");
        }

        return writesHeld;
    }

    public void Dispose()
    {
        _release.Set();
        _thread.Join();
        _release.Dispose();
    }
}
