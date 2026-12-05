using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Ordered;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// A split between the entries of two keys gives the parent a separator under the edge identity below every
// one, so that the one descent of a search from the start of the second key passes right of it and lands on
// the first entry of that key (docs/design/ordered-index.md, "Writes"). The split at the insert point ends a
// leaf where the run of one key meets the entries of the next, as 16 keys taken in turn make it: with the
// first entry of the right leaf as the separator, each such search would descend into the leaf before, land
// after its last entry and descend again at its fence. ByNumber of Counted takes 400 entries of each of 16
// keys, in turn; for every key, a descent at or after the key from its start lands on its first entry, and
// a descent before the key's end on its last. The test states that the first entry of some key starts a
// leaf other than the first.
public sealed class SearchAtAKeyBoundaryTests
{
    private const int Keys = 16;

    private const int EntriesOfAKey = 400;

    [Fact]
    public void A_descent_from_the_start_of_a_key_lands_on_its_first_entry_where_a_split_at_the_insert_point_ended_a_leaf()
    {
        using var tree = new SplitTree(IndexSchema.Utf8, "Counted", "ByNumber");
        var firsts = new byte[Keys][];
        var lasts = new byte[Keys][];

        for (var item = 0; item < Keys * EntriesOfAKey; item++)
        {
            var key = item % Keys;
            var (entry, _) = tree.InsertNew((long)key);

            firsts[key] ??= entry;
            lasts[key] = entry;
        }

        tree.ExpectHeld();
        Assert.Contains(Enumerable.Range(1, Keys - 1), key => tree.LeafOf(firsts[key]).Place == 0);

        for (var key = 0; key < Keys; key++)
        {
            var first = tree.Index.Tree.Seek(AtEdge(firsts[key], default), SeekSideEnum.AtOrAfter);
            var last = tree.Index.Tree.Seek(AtEdge(lasts[key], SearchKey.AfterEvery), SeekSideEnum.Before);

            Assert.True(first.HasEntry, $"A descent from the start of key {key} lands after the last entry of a leaf.");
            Assert.Equal(firsts[key], first.Entry.ToArray());
            Assert.True(last.HasEntry, $"A descent before the end of key {key} lands before the first entry of a leaf.");
            Assert.Equal(lasts[key], last.Entry.ToArray());
        }
    }

    // A copy of the entry under the identity given: what a search by its key compares from an edge.
    private static byte[] AtEdge(byte[] entry, RootHandle edge)
    {
        var probe = (byte[])entry.Clone();

        IndexLayout.WriteIdentity(probe, edge);

        return probe;
    }
}
