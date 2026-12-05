namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// The record of a leaf by which the writer tells a run from other inserts (docs/design/ordered-index.md,
// "Writes"): LastInsert, 1 plus the place of the entry the last insert placed, 0 for none, and RunLength,
// the consecutive inserts each placed right after the one before, up to the threshold of a run of the
// index. An insert continues the run when LastInsert is not 0 and its place is LastInsert, so an insert
// at the first place of a leaf never does. The last leaf keeps the rule of appends, and every leaf an
// insert into it writes stores a cleared record. ByNumber of Counted, threshold 29 (SplitTree.Counted).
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
}
