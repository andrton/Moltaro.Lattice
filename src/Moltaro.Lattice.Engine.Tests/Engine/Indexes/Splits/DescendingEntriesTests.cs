namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// An entry placed before the one the last insert placed never continues a run, so descending entries are
// treated as random (docs/design/ordered-index.md, "Writes"). The first of them may continue a run that
// ended at the end of a full leaf: it takes the split at the end of the leaf and starts a leaf alone. Each
// later one lands in front of the one before it, and leaves split in the middle: no chain of leaves of one
// entry forms. ByNumber of Counted (SplitTree.Counted), whose last leaf holds one entry.
public sealed class DescendingEntriesTests
{
    [Fact(Skip = RunSplit.NotImplemented)]
    public void Descending_entries_inside_the_tree_never_count_a_run_and_leave_no_leaf_of_one_entry()
    {
        using var tree = SplitTree.Counted(before: 61, after: 0);
        var splits = new List<SplitKindEnum>();

        for (var number = 30_999L; number > 30_700; number--)
        {
            var (entry, kind) = tree.InsertNew(number);

            splits.Add(kind);
            Assert.Equal(0, tree.LeafOf(entry).RunLength);
        }

        Assert.Contains(SplitKindEnum.Middle, splits);
        Assert.DoesNotContain(splits, SplitWatch.AtTheInsertPoint);
        Assert.DoesNotContain(tree.Leaves().SkipLast(1), leaf => leaf.Count == 1);
        tree.ExpectHeld();
    }

    // A run of 30 fills the first leaf from 31 entries to the threshold; the first descending entry
    // continues it and splits at the end of the leaf; the others land in the full leaf, whose record that
    // split cleared, each in front of the one before.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void Descending_entries_after_a_run_at_the_end_of_a_full_leaf_split_it_once_at_the_end_and_then_in_the_middle()
    {
        using var tree = SplitTree.Counted(before: 31, after: 0);
        var last = 30 * SplitTree.Spacing;

        for (var insert = 1; insert <= 30; insert++)
        {
            tree.InsertNew(last + insert);
        }

        var splits = new List<SplitKindEnum>();

        for (var number = 60_999L; number > 60_799; number--)
        {
            splits.Add(tree.InsertNew(number).Kind);
        }

        Assert.Equal(SplitKindEnum.AtTheEnd, splits[0]);
        Assert.Contains(SplitKindEnum.Middle, splits);
        Assert.DoesNotContain(splits.Skip(1), SplitWatch.AtTheInsertPoint);
        Assert.Single(tree.Leaves().SkipLast(1), leaf => leaf.Count == 1);
        tree.ExpectHeld();
    }
}
