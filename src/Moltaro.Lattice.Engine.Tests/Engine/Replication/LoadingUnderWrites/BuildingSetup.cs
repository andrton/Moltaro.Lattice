using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Storage.Allocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites;

// What a test gives the nodes of BuildingChild beside their defaults.
internal sealed class BuildingSetup
{
    // The PendingDeliveryByteLimit of the master.
    public long? Limit { get; init; }

    // The master is Durable with it, and MemoryOnly without.
    public ControlledProvider? Store { get; init; }

    // The clock by which the master counts the generations of the operation IDs it accepts.
    public TimeProvider? OperationTime { get; init; }

    // 8 MiB more, which take many sends.
    public bool LargeBase { get; init; }

    // Called before each send of the base of the load that is held, its first changes made.
    public Func<BuildingChild, Task>? DuringBase { get; init; }

    // The frame to pass in the place of a second change the master then makes during each load; null drops it.
    public Func<WireFrame, WireFrame?>? SecondChange { get; init; }

    public NativeAllocator? ChildMemory { get; init; }

    // In place of each send of the child.
    public Func<Socket, ReadOnlyMemory<byte>, CancellationToken, ValueTask<int>>? ChildSend { get; init; }

    public Action<LatticeOperationId>? Submitting { get; init; }

    // Called by the child after the build of a load that is not its first.
    public Action? AfterTheBuild { get; init; }

    // Called before the child begins to follow, once it is Ready.
    public Action? BeforeFollowing { get; init; }

    // Ends the open of the child.
    public CancellationToken Cancellation { get; init; }
}
