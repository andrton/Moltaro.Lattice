using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Ordered;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.IndexEntries;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Tree;

// The tree of an index keeps the shape of a B+tree through every change (docs/design/ordered-index.md,
// "Nodes in the arena", "Writes"): the entries of a leaf lie in the order of the index; separator i of
// an inner node is above every entry below child i and at or below every entry below child i + 1; every
// leaf lies at level 0 and every child one level below its parent; the tree holds exactly the entries
// added and not taken away, and its bytes are those of its live nodes. A tree left without entries
// holds no node, and once every publication is made nothing is left reserved beyond the standing reserve
// of the index, the need of one change of key at the tree it has (ReservationNeed). The test works the
// parts themselves (StandaloneIndex), as ContradictionTests does: an arena with a root layout, which holds
// the roots of the entries as well, the retired list, and the index of Counted, whose writer it is, through
// inserts and removes of random keys, many of them equal, until the tree has three levels, and checks the
// shape after every change while it is small and after every sixteenth later, and at the end.
public sealed class TreeShapeTests
{
    [Theory]
    [InlineData(20261119, 6_000)]
    [InlineData(7, 6_000)]
    public void Tree_keeps_its_shape_and_its_entries_through_random_inserts_and_removes(int seed, int changes)
    {
        using var parts = new StandaloneIndex(IndexSchema.Utf8, "Counted", "ByNumber");
        var index = parts.Index;
        var random = new Random(seed);
        var held = new List<byte[]>();

        for (var change = 0; change < changes; change++)
        {
            if (held.Count == 0 || random.Next(4) > 0)
            {
                var entry = EntryOf(parts.Item, index, new RootHandle(1, (uint)change), random.Next(50));

                Assert.True(index.Tree.TryReserve(inserts: 1, removes: 0));
                index.Tree.Insert(entry);
                held.Add(entry);
            }
            else
            {
                var place = random.Next(held.Count);

                Assert.True(index.Tree.TryReserve(inserts: 0, removes: 1));
                index.Tree.Remove(held[place]);
                held.RemoveAt(place);
            }

            parts.Retired.Drain();

            if (held.Count < 200 || change % 16 == 0)
            {
                ExpectShape(index, held);
            }
        }

        ExpectShape(index, held);

        Assert.True(index.Tree.Height >= 3, $"{held.Count} entries made a tree of {index.Tree.Height} levels.");

        foreach (var entry in held)
        {
            Assert.True(index.Tree.TryReserve(inserts: 0, removes: 1));
            index.Tree.Remove(entry);
        }

        parts.Retired.Drain();

        Assert.Equal((0, 0L, 0L), (index.Tree.Height, TreeWalk.CountOf(index), TreeWalk.BytesOf(index)));
        Assert.True(parts.Item.Arena.Counters.PreparedBytes <= ReservationNeed.OfOneChangeOfKey(height: 0, room: 0, index.Layout.LeastSeparators) * index.Layout.NodeBytes, "The arena holds prepared bytes beyond the reserve of the empty tree.");
        Assert.Equal(0, parts.Item.Arena.Counters.RetiredBytes);
    }

    // The tree holds exactly the entries given, in the order of the index, in the shape of a B+tree
    // (TreeShape).
    private static void ExpectShape(SecondaryIndex index, List<byte[]> held)
    {
        var expected = held.Select(Convert.ToHexString).Order(StringComparer.Ordinal);

        Assert.Equal(expected, TreeShape.EntriesOf(index).Select(Convert.ToHexString).Order(StringComparer.Ordinal));
    }
}
