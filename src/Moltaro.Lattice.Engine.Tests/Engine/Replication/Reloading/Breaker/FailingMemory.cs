using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Storage.Allocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// The native memory of a child, which must hold nothing of a load that has ended when the next one takes any, and which
// fails about every so many requests, but never for two attempts of one reload. The child asks under its lock of the writes.
internal sealed class FailingMemory(Random random, int failsOneIn) : NativeAllocator
{
    private int _outstanding;

    private volatile bool _failing;

    // Between the end of one load and Ready with the next: the old one is freed, and one attempt has been refused.
    private volatile bool _isLoading;

    private volatile bool _wasRefused;

    public int Outstanding => Volatile.Read(ref _outstanding);

    public void Start() => _failing = failsOneIn > 0;

    public void Stop() => _failing = false;

    public void Reach(ReloadStepEnum step)
    {
        switch (step)
        {
            case ReloadStepEnum.Freed:
                Assert.Equal(0, Outstanding);
                _isLoading = true;
                break;
            case ReloadStepEnum.Refused:
                Assert.Equal(0, Outstanding);
                _wasRefused = true;
                break;
            case ReloadStepEnum.Published:
                _isLoading = false;
                _wasRefused = false;
                break;
        }
    }

    public override nint Allocate(int size)
    {
        if (_failing && _isLoading && !_wasRefused && random.Next(failsOneIn) == 0)
        {
            throw new OutOfMemoryException("The memory of the probe failed.");
        }

        var memory = base.Allocate(size);
        Interlocked.Increment(ref _outstanding);
        return memory;
    }

    public override void Free(nint memory)
    {
        Interlocked.Decrement(ref _outstanding);
        base.Free(memory);
    }
}
