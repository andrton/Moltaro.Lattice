using Moltaro.Lattice.Storage.Allocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The memory of a child whose requests fail with what the test makes, for a failure of the child itself in the middle of a
// load.
internal sealed class DefectiveAllocator : NativeAllocator
{
    private volatile Func<Exception>? _failure;

    // While it is set, every request fails with a new exception of it.
    public Func<Exception>? Failure
    {
        get => _failure;
        set => _failure = value;
    }

    public override nint Allocate(int size) => _failure is { } failure ? throw failure() : base.Allocate(size);
}
