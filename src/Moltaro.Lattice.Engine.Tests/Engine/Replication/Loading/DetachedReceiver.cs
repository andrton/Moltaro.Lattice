using Moltaro.Lattice.Engine.Child.Loading;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Loading;

// A receiver for tests that feed one entity type directly, without opening a child.
// The test owns the arena and can inspect the state left by a refused transaction.
internal static class DetachedReceiver
{
    public static (ReceivedChanges Received, EntityTable Table, RootTable Roots, PositionClock Clock) Create(
        Arena arena,
        LatticeSchema schema,
        LatticeEntityType type,
        Lock writes,
        Action fault,
        Action<int, uint, Arena, RootTable>? beforeRootListGrowth = null,
        Action? beforeScratchAllocation = null)
    {
        var owner = new object();
        var roots = new RootTable(new MemoryBudget(), pageLimit: null, countsLifetimes: true);
        var lifecycle = ReadyLifecycle.Of(owner);
        var epochs = new ReadEpochs(lifecycle);
        var retired = new RetiredMemory(epochs, arena, roots);
        var clock = new PositionClock(1, lifecycle);

        var table = EntityTable.Open(type, schema, arena, roots, epochs, retired, clock, new ResidentViews(arena, schema.StringEncoding), seed: 0);
        var tables = new EntityTables([table]);
        var publisher = new ChangePublisher(arena, roots, retired, clock, tables);
        var received = new ReceivedChanges(arena, roots, retired, clock, epochs, tables, publisher, writes,
            new CloseBarrier(owner), fault, beforeRootListGrowth, beforeScratchAllocation);

        return (received, table, roots, clock);
    }
}
