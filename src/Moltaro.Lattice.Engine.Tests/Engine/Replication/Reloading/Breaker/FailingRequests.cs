using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Storage.Allocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// The native memory of a child each of whose loads fails by a defect at one of its first requests, from its first reload
// until it is stopped. The segments of the child have to be small, so that each load asks more often. The child asks under its
// lock of the writes.
internal sealed class FailingRequests(Random random) : NativeAllocator
{
    private const int LatestRequest = 3;

    private volatile bool _failing;

    // From the end of one load until the next is served: every request is of a load.
    private volatile bool _isLoading;

    private HeldEngineCallback? _hold;

    private int _untilFailure;

    private int _failures;

    private int _outstanding;

    // The loads that failed so.
    public int Failures => Volatile.Read(ref _failures);

    public int Outstanding => Volatile.Read(ref _outstanding);

    public void Start() => _failing = true;

    public void Stop() => _failing = false;

    // Holds the child in the next load that fails, before it does.
    public HeldEngineCallback HoldNextFailure()
    {
        var held = new HeldEngineCallback();
        Volatile.Write(ref _hold, held);
        return held;
    }

    public void Reach(ReloadStepEnum step) => _isLoading = step switch
    {
        ReloadStepEnum.Freed => true,
        ReloadStepEnum.Published => false,
        _ => _isLoading,
    };

    public override nint Allocate(int size)
    {
        if (_failing && _isLoading && --_untilFailure < 0)
        {
            _untilFailure = random.Next(LatestRequest);
            Interlocked.Increment(ref _failures);
            Interlocked.Exchange(ref _hold, null)?.Hold();
            throw new InvalidOperationException("A defect of the child.");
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
