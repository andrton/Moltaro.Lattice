using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// What a test gives the child of ReloadingNodes beside the defaults of those nodes.
internal sealed class ReloadSetup
{
    // It has the entity types of the rounds and the notes.
    public LatticeSchema Schema { get; init; } = ReloadSchema.Schema;

    public TimeSpan? ReloadReadTimeout { get; init; }

    public TimeSpan? ReadTimeLimit { get; init; }

    public Func<long>? ReadTimestamps { get; init; }

    public Action<LatticeOperationId>? OperationSubmitting { get; init; }

    public NativeAllocator? Allocator { get; init; }

    // The memory of the instance and the size of its segments.
    public ArenaOptions? Arena { get; init; }

    // The pages of the table of the entities the child has, each of RootTable.EntriesPerPage slots.
    public int? RootPageLimit { get; init; }

    // The clock of the child but for its reads during a reload and its waits for a position. It is the time of the machine: the
    // child tries again and again by itself, and how often is no matter of these tests.
    public CountedTime Time { get; } = new();

    // Null: the child draws its own, as every instance does (EngineTestInputs.IndexSeed).
    public ulong? IndexSeed { get; init; }

    // The clock by which the master counts the generations of the operation IDs it accepts.
    public TimeProvider? MasterTime { get; init; }

    public Action? BeforeMaintenanceWrites { get; init; }

    // Called when the memory has refused a load, before the child tries once more (ReloadStepEnum.Refused).
    public Action? Refused { get; init; }

    public Action<ChildSender, ForwardedCall>? BeforeWriteAdmission { get; init; }

    // Called at each load that the master sends after the first one of the child, once the load has begun and before the
    // child hears of it, in place of the note: what it writes there the child has to catch up with.
    public Func<EngineDatabase, Task>? DuringEachReload { get; init; }

    // The length of the data of an entry.
    public int Data { get; init; } = ReloadSchema.SmallData;
}
