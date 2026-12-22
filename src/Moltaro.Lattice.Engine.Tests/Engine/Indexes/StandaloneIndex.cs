using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Tests.Storage.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes;

// One secondary index of a test schema opened by its parts, without a database, for the tests that work the
// tree themselves: the arena of the index (Item), with the root layout of its entity type, a second arena
// for the roots its entries are made from (Roots), so that the arena of the index can hold its nodes alone,
// and the retired list the index retires its nodes into, over read epochs no read enters. A test may keep
// its roots in the arena of the index instead, and then leaves Roots empty. Each test keeps
// its own policy of reservation and of draining; this type only opens the parts and disposes of the two
// arenas, which hold every block the index and its roots took.
internal sealed class StandaloneIndex : IDisposable
{
    public StandaloneIndex(LatticeSchema schema, string entityType, string indexName, long memoryLimit = RootArena.DefaultMemoryLimit)
    {
        Item = new RootArena(schema, entityType, memoryLimit);
        Roots = new RootArena(schema, entityType);
        Retired = new RetiredMemory(new ReadEpochs(ReadyLifecycle.Of(new object())), Item.Arena, new RootTable(new MemoryBudget(), pageLimit: null, countsLifetimes: false));
        Assert.True(Item.EntityType.TryGetIndex(indexName, out var definition));
        Index = SecondaryIndex.Open(definition, Item.Layout, Item.Arena, Retired);
    }

    // The arena of the index, whose memory limit is the one given.
    public RootArena Item { get; }

    // The arena of the roots the entries are made from.
    public RootArena Roots { get; }

    public RetiredMemory Retired { get; }

    public SecondaryIndex Index { get; }

    public void Dispose()
    {
        Item.Dispose();
        Roots.Dispose();
    }
}
