using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Reservation.LevelBoundParts;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// The record of a leaf by which the writer tells a run from other inserts (docs/design/ordered-index.md,
// "Writes"): LastInsert, 1 plus the place of the entry the last insert placed, 0 for none, and RunLength,
// the consecutive inserts each placed right after the one before, up to the threshold of a run of the
// index. An insert continues the run when LastInsert is not 0 and its place is LastInsert, so an insert
// at the first place of a leaf never does. The last leaf keeps the rule of appends, and every leaf an
// insert into it writes stores a cleared record. ByNumber of Counted, threshold 29 (SplitTree.Counted), and
// ByPair of Paired, whose leaf credit 2 is below the entries a node holds of the widest, so that its
// threshold is 4 (SplitTree.Paired).
public sealed class RunRecordTests
{
    [Fact(Skip = RunSplit.NotImplemented)]
    public void Inserts_each_placed_right_after_the_one_before_count_a_run_up_to_the_threshold_in_a_leaf_that_is_not_the_last()
    {
        using var tree = SplitTree.Counted(before: 20, after: 10);
        var last = 19 * SplitTree.Spacing;

        Assert.Equal(29, tree.Threshold);

        // The removes left the record cleared, so the first insert starts the count; 31 fill the leaf, and
        // the count stops at the threshold.
        for (var insert = 1; insert <= 31; insert++)
        {
            var (entry, kind) = tree.InsertNew(last + insert);
            var leaf = tree.LeafOf(entry);

            Assert.Equal(SplitKindEnum.None, kind);
            Assert.False(leaf.IsLast);
            Assert.Equal((20 + insert, Math.Min(insert - 1, 29)), (leaf.LastInsert, leaf.RunLength));
        }

        Assert.Equal([61, 61, 1], tree.Leaves().Select(leaf => leaf.Count));
        tree.ExpectHeld();
    }

    // The first leaf of ByPair holds eight narrow entries; a run of ten more, which fits it, counts its length
    // up to the threshold, 4, past the leaf credit, 2, and no further.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void The_run_length_counts_up_to_four_in_an_index_whose_leaf_credit_is_below_four()
    {
        using var tree = SplitTree.Paired(narrow: 8);
        var last = 7 * SplitTree.Spacing;

        Assert.Equal((4, 2), (tree.Threshold, ReservationNeed.CreditsOf(tree.Index.Layout).Leaf));

        for (var insert = 1; insert <= 10; insert++)
        {
            var key = KeyOf(last + insert, 10);
            var (entry, kind) = tree.InsertNew(key, key);
            var leaf = tree.LeafOf(entry);

            Assert.Equal(SplitKindEnum.None, kind);
            Assert.Equal((8 + insert, Math.Min(insert - 1, 4)), (leaf.LastInsert, leaf.RunLength));
        }

        tree.ExpectHeld();
    }

    [Fact(Skip = RunSplit.NotImplemented)]
    public void An_insert_at_another_place_of_the_leaf_starts_the_count_again()
    {
        using var tree = SplitTree.Counted(before: 20, after: 10);
        var last = 19 * SplitTree.Spacing;

        for (var insert = 1; insert <= 6; insert++)
        {
            tree.InsertNew(last + insert);
        }

        var elsewhere = tree.LeafOf(tree.InsertNew(500L).Entry);
        var after = tree.LeafOf(tree.InsertNew(501L).Entry);
        var back = tree.LeafOf(tree.InsertNew(last + 7).Entry);

        Assert.Equal((2, 0), (elsewhere.LastInsert, elsewhere.RunLength));
        Assert.Equal((3, 1), (after.LastInsert, after.RunLength));
        Assert.Equal((29, 0), (back.LastInsert, back.RunLength));
    }

    [Fact(Skip = RunSplit.NotImplemented)]
    public void Inserts_at_the_first_place_of_a_leaf_never_continue_a_run()
    {
        using var tree = SplitTree.Counted(before: 20, after: 10);

        for (var number = -1L; number >= -10; number--)
        {
            var leaf = tree.LeafOf(tree.InsertNew(number).Entry);

            Assert.Equal((0, 1, 0), (leaf.Place, leaf.LastInsert, leaf.RunLength));
        }
    }

    // Appends make a first leaf and a last one; inserts at consecutive places inside the last leaf, which
    // would continue a run in another leaf, keep its record cleared, and the one that does not fit splits it
    // in the middle into two leaves with cleared records.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void The_last_leaf_and_every_leaf_an_insert_into_it_writes_keep_a_cleared_record()
    {
        using var tree = new SplitTree(IndexSchema.Utf8, "Counted", "ByNumber");

        for (var number = 0L; number < 100; number++)
        {
            var leaf = tree.LeafOf(tree.InsertNew(number * SplitTree.Spacing).Entry);

            Assert.True(leaf.IsLast);
            Assert.Equal((0, 0), (leaf.LastInsert, leaf.RunLength));
        }

        Assert.Equal([61, 39], tree.Leaves().Select(leaf => leaf.Count));

        for (var insert = 1L; insert <= 22; insert++)
        {
            var (entry, kind) = tree.InsertNew((80 * SplitTree.Spacing) + insert);
            var leaf = tree.LeafOf(entry);

            Assert.Equal(SplitKindEnum.None, kind);
            Assert.True(leaf.IsLast);
            Assert.Equal((0, 0), (leaf.LastInsert, leaf.RunLength));
        }

        var (overflow, split) = tree.InsertNew((80 * SplitTree.Spacing) + 23);
        var leaves = tree.Leaves();

        Assert.Equal(SplitKindEnum.Middle, split);
        Assert.Equal(3, leaves.Count);
        Assert.All(leaves.Skip(1), leaf => Assert.Equal((0, 0), (tree.LeafOf(leaf.Entries[0]).LastInsert, leaf.RunLength)));
        Assert.Equal((0, 0), (tree.LeafOf(overflow).LastInsert, tree.LeafOf(overflow).RunLength));
        tree.ExpectHeld();
    }

    // Entries in the order of their keys make leaves of 61, 61, 61 and 1; the second loses the 30 entries
    // after its 15th, and a run of 30 after the 15th fills it again, to the threshold, its last insert in front
    // of its 16 other entries. The leaves after it go, entry by entry, and it becomes the last leaf with the
    // record it held, since a remove copies only the leaf it edits. A continuation that does not fit then
    // splits it in the middle, by the rule of the last leaf, and both halves store a cleared record.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_leaf_that_becomes_the_last_with_a_run_at_the_threshold_splits_in_the_middle_and_keeps_cleared_records()
    {
        using var tree = new SplitTree(IndexSchema.Utf8, "Counted", "ByNumber");
        var entries = new List<byte[]>();

        for (var number = 0L; number < 184; number++)
        {
            entries.Add(tree.InsertNew(number * SplitTree.Spacing).Entry);
        }

        Assert.Equal([61, 61, 61, 1], tree.Leaves().Select(leaf => leaf.Count));

        for (var place = 61 + 15; place < 61 + 45; place++)
        {
            tree.Remove(entries[place]);
        }

        var head = (61 + 14) * SplitTree.Spacing;
        byte[] run = [];

        for (var insert = 1; insert <= 30; insert++)
        {
            run = tree.InsertNew(head + insert).Entry;
        }

        foreach (var entry in entries.Skip(122))
        {
            tree.Remove(entry);
        }

        var full = tree.LeafOf(run);

        Assert.Equal([61, 61], tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal((61, 45, 29, true), (full.Count, full.LastInsert, full.RunLength, full.IsLast));

        var (overflow, split) = tree.InsertNew(head + 31);

        Assert.Equal(SplitKindEnum.Middle, split);
        Assert.Equal([61, 31, 31], tree.Leaves().Select(leaf => leaf.Count));
        Assert.All(tree.Leaves().Skip(1), leaf => Assert.Equal((0, 0), (tree.LeafOf(leaf.Entries[0]).LastInsert, leaf.RunLength)));
        Assert.Equal((0, 0), (tree.LeafOf(overflow).LastInsert, tree.LeafOf(overflow).RunLength));
        tree.ExpectHeld();
    }
}
