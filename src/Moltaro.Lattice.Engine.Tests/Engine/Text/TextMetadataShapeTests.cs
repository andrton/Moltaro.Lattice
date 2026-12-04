using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Text;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Text.TextMetadataTestAccess;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;
using static Moltaro.Lattice.TestSupport.Memory.RuntimeLayout;

namespace Moltaro.Lattice.Engine.Tests.Engine.Text;

// Writer capacity follows the live set independently of the stable IDs' spread.
// Directory, leaf, writer, active bucket, old bucket and reader-held bytes are
// separate in the storage accounting (arena-protocol.md; storage-and-maintenance.md).
public sealed class TextMetadataShapeTests
{
    private const int IdsPerLeaf = 64;
    private const int Leaves = 4;
    private const int Entries = Leaves * IdsPerLeaf;

    [Theory]
    [MemberData(nameof(TextSchema.Encodings), MemberType = typeof(TextSchema))]
    public async Task Sparse_ids_keep_one_small_locator_leaf_each_and_the_same_writer_room_as_dense_ids(string encoding)
    {
        var schema = TextSchema.Of(encoding);
        var masterAllocator = new CountingNativeAllocator();
        var childAllocator = new CountingNativeAllocator();
        await using var master = await ReplicationNodes.OpenMasterAsync(schema, Inputs(masterAllocator, 101));
        var prepared = Enumerable.Range(1, Entries).Select(id => Depot(id)).ToArray();
        await PutAsync(master, prepared[..1]);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, Inputs(childAllocator, 313));
        var loaded = await PutAsync(master, prepared[1..]);
        await child.WaitForPositionAsync(loaded);

        var initialMaster = EntryIds(master, prepared);
        var initialChild = EntryIds(child, prepared);
        var survivors = initialMaster.GroupBy(entry => entry.Id / IdsPerLeaf).Take(Leaves).Select(group => group.First().Key).ToHashSet();
        Assert.Equal(Leaves, survivors.Count);
        Assert.Equal(Leaves, initialChild.Where(entry => survivors.Contains(entry.Key)).Select(entry => entry.Id / IdsPerLeaf).Distinct().Count());

        var expandedMaster = Settle(master);
        var expandedChild = Settle(child);
        var delete = child.CreateWriteBatch();
        foreach (var item in prepared)
        {
            if (!survivors.Contains(item.Id))
            {
                delete.Delete<TextSchema.Depot>(item.Id);
            }
        }

        var removed = await delete.CommitAsync().AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(removed.Position);
        var expected = prepared.Where(item => survivors.Contains(item.Id)).ToArray();
        var freshMaster = await OpenFreshAsync(schema, expected, 101);
        var freshChild = await OpenFreshAsync(schema, expected, 313);
        var one = await OpenFreshAsync(schema, expected[..1], 997);

        ExpectSparse(master, masterAllocator, initialMaster, expected, expandedMaster, freshMaster, one, encoding);
        ExpectSparse(child, childAllocator, initialChild, expected, expandedChild, freshChild, one, encoding);
    }

    [Theory]
    [MemberData(nameof(TextSchema.Encodings), MemberType = typeof(TextSchema))]
    public async Task A_reader_local_keeps_one_old_leaf_after_its_smaller_replacement_is_published(string encoding)
    {
        var schema = TextSchema.Of(encoding);
        var allocator = new CountingNativeAllocator();
        await using var node = await EngineMaster.OpenAsync(schema, Inputs(allocator, 101));
        var values = Enumerable.Range(1, IdsPerLeaf - 1).Select(Depot).ToArray();
        await PutAsync(node, values);
        var dense = Settle(node);
        var keeper = values[0];
        var id = TextIds(node, "Depot", "Area", [keeper.Id])[keeper.Id];
        var before = CaptureLeaf(node, id);
        Assert.Equal(Bytes(dense.LocatorLeaves), LeafBytes(before));

        var delete = node.CreateWriteBatch();
        foreach (var other in values[1..])
        {
            delete.Delete<TextSchema.Depot>(other.Id);
        }

        await delete.CommitAsync().AsTask().WaitAsync(Bound);
        var sparse = Settle(node);
        var current = CaptureLeaf(node, id);
        Assert.NotSame(before, current);
        Assert.NotSame(before.Addresses, current.Addresses);
        Assert.NotSame(before.Ordinals, current.Ordinals);
        Assert.Equal(Bytes(sparse.LocatorLeaves), LeafBytes(current));
        Assert.True(Bytes(sparse.LocatorLeaves) < Bytes(dense.LocatorLeaves));

        // This holder represents a managed local at the locator acquire.
        // Its objects are outside the engine's current-tree ledger: the locator holds the two arrays
        // of its one current leaf and no other.
        ExpectAccounting(node);
        ExpectAtRest(node, allocator);
        Assert.Equal(2, sparse.LocatorLeaves.Count);
        Assert.Equal(keeper.Area, node.Set<TextSchema.Depot>().Get(keeper.Id)?.Area);
        GC.KeepAlive(before);
    }

    private static TextLocator.Leaf CaptureLeaf(EngineDatabase node, uint id) =>
        UnderWrites(node, parts =>
        {
            var leaf = parts.Arena.Texts.Locator.LeafOf(id);
            Assert.NotNull(leaf);
            return leaf;
        });

    // The arrays of a leaf, sized by the layout of the runtime.
    private static long LeafBytes(TextLocator.Leaf leaf) =>
        ArrayBytes(typeof(long), leaf.Addresses.Length) + ArrayBytes(typeof(int), leaf.Ordinals.Length);

    private static async Task<TextCapacity> OpenFreshAsync(LatticeSchema schema, TextSchema.Depot[] entries, ulong seed)
    {
        await using var node = await EngineMaster.OpenAsync(schema, Inputs(new CountingNativeAllocator(), seed));
        await PutAsync(node, entries);
        return Settle(node);
    }

    private static void ExpectSparse(EngineDatabase node, CountingNativeAllocator allocator, (long Key, uint Id)[] initialIds, TextSchema.Depot[] expected,
        TextCapacity expanded, TextCapacity dense, TextCapacity singleton, string encoding)
    {
        var sparse = Settle(node);
        var expectedKeys = expected.Select(item => item.Id).ToHashSet();
        var survivingIds = EntryIds(node, expected);
        Assert.Equal(initialIds.Where(entry => expectedKeys.Contains(entry.Key)), survivingIds);
        Assert.Equal(Leaves, survivingIds.Select(entry => entry.Id / IdsPerLeaf).Distinct().Count());

        var sparseLeaves = Bytes(sparse.LocatorLeaves);
        Assert.Equal(Leaves * Bytes(singleton.LocatorLeaves), sparseLeaves);
        Assert.True(sparseLeaves < Bytes(expanded.LocatorLeaves));
        Assert.Equal(Bytes(dense.WriterMetadata), Bytes(sparse.WriterMetadata));
        Assert.Equal(Bytes(dense.ActiveBuckets), Bytes(sparse.ActiveBuckets));
        Assert.False(sparse.Migrating);
        Assert.Equal(2 * Leaves, sparse.LocatorLeaves.Count);
        ExpectAccounting(node);
        ExpectAtRest(node, allocator);

        var set = node.Set<TextSchema.Depot>();
        Assert.All(expected, item => Assert.Equal(item.Area, set.Get(item.Id)?.Area));
        var counts = EntryCounts.Of(node, encoding);
        Assert.Equal(expected.Select(item => item.Area).Order(), counts.Keys.Order());
        Assert.All(counts.Values, count => Assert.Equal(1L, count));
    }

    private static (long Key, uint Id)[] EntryIds(EngineDatabase node, TextSchema.Depot[] values) =>
        [.. TextIds(node, "Depot", "Area", values.Select(item => item.Id)).OrderBy(entry => entry.Key).Select(entry => (entry.Key, entry.Value))];

    private static async Task<LatticePosition> PutAsync(EngineDatabase node, TextSchema.Depot[] values)
    {
        var batch = node.CreateWriteBatch();
        foreach (var item in values)
        {
            batch.Insert(item);
        }

        return (await batch.CommitAsync().AsTask().WaitAsync(Bound)).Position;
    }

    private static TextSchema.Depot Depot(int id) => new()
    {
        Id = id,
        Area = new string('t', id % 2 == 0 ? 128 : 4_400) + "é" + id.ToString("D5", CultureInfo.InvariantCulture),
    };

    private static EngineTestInputs Inputs(CountingNativeAllocator allocator, ulong seed) =>
        new() { Allocator = allocator, IndexSeed = seed, DisableBackgroundMaintenance = true };

    private static TextCapacity Settle(EngineDatabase node)
    {
        node.DrainRetired();
        for (var turn = 0; turn < Entries * Entries; turn++)
        {
            var used = -1;
            TextCapacity? snapshot = null;
            if (!node.TryRunMaintenanceStep(parts =>
            {
                used = parts.Arena.Texts.Maintain(64);
                snapshot = TextCapacity.Of(parts.Arena.Texts);
            }))
            {
                continue;
            }

            Assert.InRange(used, 0, 64);
            if (used == 0)
            {
                Assert.NotNull(snapshot);
                Assert.False(snapshot.Migrating);
                return snapshot;
            }
        }

        throw new InvalidOperationException("The metadata did not settle with a fixed set of live texts.");
    }

}
