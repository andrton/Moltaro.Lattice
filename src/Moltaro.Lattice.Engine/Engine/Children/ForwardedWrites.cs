using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Children;

// What a master gives the writes its children forward: its write path, its lifecycle, the tables of the
// entity types it stores by the identity of their entity type, the memory limit of its arena, above which
// the length a request announces is refused at its first frame, and what the check of a received root
// needs (RequestReceiver). One for the master, shared by the receivers of all its connections.
internal sealed class ForwardedWrites
{
    public ForwardedWrites(WriteCoordinator coordinator, InstanceLifecycle lifecycle, EntityTables tables, Arena arena)
    {
        Coordinator = coordinator;
        Lifecycle = lifecycle;
        Tables = tables;
        Arena = arena;
        MostDescriptors = tables.InSchemaOrder.Select(table => table.Layout.Structure.DescriptorCount).DefaultIfEmpty().Max();
    }

    // The most descriptors a root of an entity type the master stores has: the length of the starts the check
    // of a received root keeps (Replication.Load.BlockImport).
    public int MostDescriptors { get; }

    public WriteCoordinator Coordinator { get; }

    // The clock the arrival of a request is read on, and its deadline decided by (Writes.ForwardedDeadline).
    public TimeProvider OperationTime => Coordinator.OperationTime;

    // The lifecycle of the master, which a refusal of a request by memory is ranked below
    // (RequestReceiver).
    public InstanceLifecycle Lifecycle { get; }

    public EntityTables Tables { get; }

    // The limit in force of the arena, the memory budget of the master.
    public long MemoryLimit => Arena.MemoryLimit;

    // The budget of the master, which the buffers of the connections and the requests are charged to.
    public MemoryBudget Budget => Arena.Budget;

    // The arena of the master, which the import of a receiver checks received roots against
    // (RequestReceiver).
    public Arena Arena { get; }
}
