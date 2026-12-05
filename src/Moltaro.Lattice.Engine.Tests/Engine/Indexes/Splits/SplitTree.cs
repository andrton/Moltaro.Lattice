using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Reservation;
using Moltaro.Lattice.Engine.Tests.Storage.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// One index of a test schema worked by its parts, as TreeShapeTests works one: its own arena, the roots of
// its entries in a second arena, and a retired list. Each change is reserved alone, published, and what it
// retired is drained, so that the next change meets the tree it left. An entry is made from the values of
// the fields of its root after Id, in their order, each under an identity of its own; the tree keeps every
// entry it holds, for ExpectHeld. The record of a leaf is read by a descent to the entry, the run lengths
// of every node by the walk of the tree (OrderedTree.Nodes).
internal sealed class SplitTree : IDisposable
{
    // The distance between the numbers of the entries of Counted that Counted builds, which leaves room
    // for a run between two of them.
    public const long Spacing = 1_000;

    private readonly RootArena _item;

    private readonly RootArena _roots;

    private readonly RetiredMemory _retired;

    private readonly List<byte[]> _held = [];

    private uint _identity = 1;

    public SplitTree(LatticeSchema schema, string entityType, string indexName)
    {
        _item = new RootArena(schema, entityType);
        _roots = new RootArena(schema, entityType);
        _retired = new RetiredMemory(new ReadEpochs(new object()), _item.Arena, new RootTable(new MemoryBudget(), pageLimit: null));
        Assert.True(_item.EntityType.TryGetIndex(indexName, out var definition));
        Index = SecondaryIndex.Open(definition, _item.Layout, _item.Arena, _retired);
    }

    public SecondaryIndex Index { get; }

    // The threshold of a run of the index (RunSplit.ThresholdOf).
    public int Threshold => RunSplit.ThresholdOf(Index.Layout);

    // The bytes a leaf holds for its entries and their offsets.
    public int Capacity => Index.Layout.PayloadBytes - NodeHeader.Size;

    // The bytes the entry takes in a leaf, its offset included.
    public int BytesOf(byte[] entry) => entry.Length + (Index.Layout.HasText ? IndexLayout.OffsetBytes : 0);

    // ByNumber of Counted whose first leaf, not the last, holds the first entries before given and the last
    // entries after given of 61, the numbers of the entries Spacing apart from 0, with a cleared record: 123
    // entries in the order of their keys make two full leaves and a last leaf of one entry, and removes take
    // the entries between from the first. The first may fall below a quarter of a leaf, as Counted(5, 0)
    // leaves it at 80 bytes, and still nothing merges: its neighbour is the second leaf, full at 976 bytes,
    // and the two together do not fit three quarters of a leaf, 738.
    // A run inserted after the entry of before − 1 lands in the first leaf at the place before.
    public static SplitTree Counted(int before, int after)
    {
        var tree = new SplitTree(IndexSchema.Utf8, "Counted", "ByNumber");
        var entries = new List<byte[]>();

        for (var number = 0L; number < 123; number++)
        {
            entries.Add(tree.InsertNew(number * Spacing).Entry);
        }

        Assert.Equal([61, 61, 1], tree.Leaves().Select(leaf => leaf.Count));

        for (var place = before; place < 61 - after; place++)
        {
            tree.Remove(entries[place]);
        }

        Assert.Equal([before + after, 61, 1], tree.Leaves().Select(leaf => leaf.Count));

        return tree;
    }

    // ByName of Named whose first leaf, not the last, holds the names given, in their order, and a cleared
    // record (CloseFirstLeaf). The names hold at least a quarter of a leaf, so that the removes merge nothing.
    public static SplitTree Named(params string[] names)
    {
        var tree = new SplitTree(SplitSchema.Schema, "Named", "ByName");

        foreach (var name in names)
        {
            tree.InsertNew(name);
        }

        tree.CloseFirstLeaf(number => [LevelBoundParts.KeyOf(number, IndexSchema.TextCopyLimit)]);
        Assert.Equal([names.Length, 1], tree.Leaves().Select(leaf => leaf.Count));

        return tree;
    }

    // ByPair of Paired, whose leaf credit 2 is below the entries a node holds of the widest, 4, so that its
    // threshold of a run is 4: the first leaf, not the last, holds the entries given of two texts of 10 bytes,
    // 32 bytes each, Spacing apart from 0, and a cleared record (CloseFirstLeaf). Eight entries or more, at
    // least a quarter of a leaf, so that the removes merge nothing.
    public static SplitTree Paired(int narrow)
    {
        var tree = new SplitTree(LevelBoundParts.Paired, "Paired", "ByPair");

        for (var number = 0L; number < narrow; number++)
        {
            var key = LevelBoundParts.KeyOf(number * Spacing, 10);

            tree.InsertNew(key, key);
        }

        tree.CloseFirstLeaf(number => [LevelBoundParts.KeyOf(number, IndexSchema.TextCopyLimit), LevelBoundParts.KeyOf(number, IndexSchema.TextCopyLimit)]);
        Assert.Equal([narrow, 1], tree.Leaves().Select(leaf => leaf.Count));

        return tree;
    }

    // The entry of a new root with the values given for its fields after Id, in their order, under a new
    // identity.
    public byte[] EntryOf(params object?[] values) => EntryOf(new RootHandle(1, _identity++), values);

    // The entry of a root with the values given under the identity of the entry given: what a rewrite of it
    // publishes.
    public byte[] RewriteOf(byte[] entry, params object?[] values) => EntryOf(IndexLayout.IdentityOf(entry), values);

    // Makes the entry of the values given and inserts it, and returns it with what the insert did.
    public (byte[] Entry, SplitKindEnum Kind) InsertNew(params object?[] values)
    {
        var entry = EntryOf(values);

        return (entry, Insert(entry));
    }

    public SplitKindEnum Insert(byte[] entry)
    {
        var watch = SplitWatch.Before(Index, entry);

        Assert.True(Index.Tree.TryReserve(inserts: 1, removes: 0));
        Index.Tree.Insert(entry);
        _retired.Drain();
        _held.Add(entry);

        return watch.After(Index, entry);
    }

    public void Remove(byte[] entry)
    {
        Assert.True(Index.Tree.TryReserve(inserts: 0, removes: 1));
        Index.Tree.Remove(entry);
        _retired.Drain();
        Assert.Equal(1, _held.RemoveAll(held => held.AsSpan().SequenceEqual(entry)));
    }

    // Replaces the entry the tree holds at the place of the one given, of the same key and identity, by it.
    public void Rewrite(byte[] entry)
    {
        Assert.True(Index.Tree.TryReserve(inserts: 1, removes: 0));
        Index.Tree.Rewrite(entry);
        _retired.Drain();
        Assert.Equal(1, _held.RemoveAll(held => Index.Order.Compare(held, entry) == 0));
        _held.Add(entry);
    }

    // The leaf that holds the entry: its count, the place of the entry, its bytes, its record, and whether
    // it is the last leaf.
    public LeafRecord LeafOf(byte[] entry)
    {
        var found = Index.Tree.Seek(entry, SeekSideEnum.AtOrAfter);

        Assert.True(found.HasEntry && found.Entry.SequenceEqual(entry), "The tree does not hold the entry.");

        var leaf = found.Leaf;

        return new LeafRecord(leaf.Count, found.Place, leaf.UsedBytes, leaf.LastInsert, leaf.RunLength, !found.HasFence);
    }

    // The leaves in the order of the tree: their entries and the run length of their records.
    public List<(int Count, List<byte[]> Entries, int RunLength)> Leaves() =>
        [.. Index.Tree.Nodes().Where(node => node.Level == 0).Select(node => (node.Items.Count, node.Items, node.RunLength))];

    // The run lengths of the inner nodes, which never keep a record.
    public List<int> InnerRunLengths() => [.. Index.Tree.Nodes().Where(node => node.Level > 0).Select(node => node.RunLength)];

    // The leaves hold exactly the entries held, in the order of the index, and no leaf is empty.
    public void ExpectHeld()
    {
        var leaves = Leaves();
        var expected = _held.Order(Comparer<byte[]>.Create((left, right) => Index.Order.Compare(left, right))).Select(Convert.ToHexString);

        Assert.All(leaves, leaf => Assert.NotEqual(0, leaf.Count));
        Assert.Equal(expected, leaves.SelectMany(leaf => leaf.Entries).Select(Convert.ToHexString));
    }

    public void Dispose()
    {
        _item.Dispose();
        _roots.Dispose();
    }

    // Entries of texts of 64 bytes, the values given for each number, after every entry the tree holds, fill
    // its one leaf until one starts a leaf of its own, and the others go again: the first leaf holds what it
    // held, is no longer the last, and keeps the cleared record the removes leave.
    private void CloseFirstLeaf(Func<long, object?[]> wide)
    {
        var fillers = new List<byte[]>();

        for (var number = 9_000_000L; Leaves().Count == 1; number++)
        {
            fillers.Add(InsertNew(wide(number)).Entry);
        }

        foreach (var filler in fillers.SkipLast(1))
        {
            Remove(filler);
        }
    }

    private byte[] EntryOf(RootHandle identity, object?[] values)
    {
        var writer = _roots.Writer();
        var fields = _roots.EntityType.Fields.Where(field => field.Name != "Id").ToList();

        Assert.Equal(fields.Count, values.Length);
        writer.SetInteger(_roots.Field("Id"), identity.Slot);

        for (var place = 0; place < fields.Count; place++)
        {
            switch (values[place])
            {
                case null:
                    writer.SetNull(fields[place]);
                    break;

                case long number:
                    writer.SetInteger(fields[place], number);
                    break;

                case string text:
                    writer.SetString(fields[place], text);
                    break;

                default:
                    throw new ArgumentException($"A value of {values[place]!.GetType().Name} is not one an entry of these tests holds.", nameof(values));
            }
        }

        return IndexEntries.EntryOf(_roots, Index.Layout, _roots.Publish(writer.Complete()), identity);
    }

    // The leaf that holds an entry, as LeafOf reads it.
    public readonly record struct LeafRecord(int Count, int Place, int UsedBytes, int LastInsert, int RunLength, bool IsLast);
}
