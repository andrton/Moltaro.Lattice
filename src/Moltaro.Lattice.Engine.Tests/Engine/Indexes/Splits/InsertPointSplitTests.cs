using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Reservation.LevelBoundParts;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// A leaf that is not the last and does not fit an insert that continues its run, with a run length of at
// least the threshold, splits at the insert point (docs/design/ordered-index.md, "Writes"): the first part
// holds the entries before the insert point and the new entry when they fit a leaf (form A), otherwise the
// entries before it alone (form B); the second part holds the rest and its first entry is the separator. At
// the end of the leaf that rewrites the leaf whole and the new entry starts a leaf alone. The part with the
// new entry stores its place there plus 1 and a run length of 0, the other part a cleared record. A shorter
// run splits the leaf in the middle, as any other insert does.
public sealed class InsertPointSplitTests
{
    // The first leaf of ByNumber holds 31 entries and a run fills it with 30 more, the last of which brings
    // the run length to the threshold, 29; the next splits at the end of the leaf. The run goes on in the leaf
    // of the new entry.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_run_at_the_threshold_at_the_end_of_a_full_leaf_leaves_it_whole_and_starts_a_leaf_with_the_new_entry()
    {
        using var tree = SplitTree.Counted(before: 31, after: 0);
        var last = 30 * SplitTree.Spacing;
        byte[] filling = [];

        for (var insert = 1; insert <= 30; insert++)
        {
            (filling, var filled) = tree.InsertNew(last + insert);
            Assert.Equal(SplitKindEnum.None, filled);
        }

        var full = tree.LeafOf(filling);

        Assert.Equal((61, 29), (full.Count, full.RunLength));

        var (entry, kind) = tree.InsertNew(last + 31);
        var alone = tree.LeafOf(entry);
        var behind = tree.Leaves()[0];

        Assert.Equal(SplitKindEnum.AtTheEnd, kind);
        Assert.Equal([61, 1, 61, 1], tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal((0, 0), (tree.LeafOf(behind.Entries[0]).LastInsert, behind.RunLength));
        Assert.Equal((1, 1, 0, false), (alone.Count, alone.LastInsert, alone.RunLength, alone.IsLast));
        Assert.All(tree.InnerRunLengths(), runLength => Assert.Equal(0, runLength));

        var next = tree.LeafOf(tree.InsertNew(last + 32).Entry);

        Assert.Equal((2, 2, 1), (next.Count, next.LastInsert, next.RunLength));
        tree.ExpectHeld();
    }

    // The first leaf holds 32 entries: the run that fills it reaches a run length of 28 only, and the next
    // insert splits the leaf in the middle.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_run_one_short_of_the_threshold_splits_a_full_leaf_in_the_middle()
    {
        using var tree = SplitTree.Counted(before: 32, after: 0);
        var last = 31 * SplitTree.Spacing;
        byte[] entry = [];

        for (var insert = 1; insert <= 29; insert++)
        {
            (entry, var kind) = tree.InsertNew(last + insert);
            Assert.Equal(SplitKindEnum.None, kind);
        }

        Assert.Equal((61, 28), (tree.LeafOf(entry).Count, tree.LeafOf(entry).RunLength));
        Assert.Equal(SplitKindEnum.Middle, tree.InsertNew(last + 30).Kind);
        Assert.Equal([31, 31, 61, 1], tree.Leaves().Select(leaf => leaf.Count));
        tree.ExpectHeld();
    }

    // The first leaf holds 15 entries before the gap and 16 after it; a run of 30 in the gap fills it, and
    // the next continuation splits it after the new entry: 46 entries, the new one last, and the 16.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_run_in_front_of_other_entries_splits_after_the_new_entry_when_the_first_part_fits_a_leaf()
    {
        using var tree = SplitTree.Counted(before: 15, after: 16);
        var last = 14 * SplitTree.Spacing;

        for (var insert = 1; insert <= 30; insert++)
        {
            Assert.Equal(SplitKindEnum.None, tree.InsertNew(last + insert).Kind);
        }

        var (entry, kind) = tree.InsertNew(last + 31);
        var first = tree.LeafOf(entry);
        var second = tree.Leaves()[1];

        Assert.Equal(SplitKindEnum.FormA, kind);
        Assert.Equal([46, 16, 61, 1], tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal((45, 46, 0), (first.Place, first.LastInsert, first.RunLength));
        Assert.Equal((0, 0), (tree.LeafOf(second.Entries[0]).LastInsert, second.RunLength));

        var next = tree.LeafOf(tree.InsertNew(last + 32).Entry);

        Assert.Equal((47, 1), (next.LastInsert, next.RunLength));
        tree.ExpectHeld();
    }

    // ByName of Named, entries of 21 bytes for a text of 10 and 75 for one of 64, threshold 5. The first leaf,
    // not the last, holds a narrow entry, six wide, then three narrow: 534 bytes. A run of six wide entries
    // after the six fills it to 984 bytes exactly, the run length at 5; the next, a seventh, fits with the
    // entries before it no more, 996 bytes, so the first part holds those alone and the second begins with
    // the new entry, the three narrow after it.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_run_whose_first_part_would_not_fit_with_the_new_entry_splits_in_front_of_it()
    {
        using var tree = new SplitTree(SplitSchema.Schema, "Named", "ByName");
        var fillers = new List<byte[]>();

        tree.InsertNew(KeyOf(100, 10));

        for (var number = 200; number <= 700; number += 100)
        {
            tree.InsertNew(KeyOf(number, 64));
        }

        foreach (var number in new[] { 800, 900, 1_000 })
        {
            tree.InsertNew(KeyOf(number, 10));
        }

        for (var number = 2_000; number <= 2_500; number += 100)
        {
            fillers.Add(tree.InsertNew(KeyOf(number, 64)).Entry);
        }

        Assert.Equal(SplitKindEnum.Appended, tree.InsertNew(KeyOf(2_600, 64)).Kind);

        foreach (var filler in fillers)
        {
            tree.Remove(filler);
        }

        Assert.Equal(5, tree.Threshold);
        Assert.Equal([10, 1], tree.Leaves().Select(leaf => leaf.Count));

        for (var number = 701; number <= 706; number++)
        {
            Assert.Equal(SplitKindEnum.None, tree.InsertNew(KeyOf(number, 64)).Kind);
        }

        var (entry, kind) = tree.InsertNew(KeyOf(707, 64));
        var second = tree.LeafOf(entry);
        var first = tree.Leaves()[0];

        Assert.Equal(SplitKindEnum.FormB, kind);
        Assert.Equal([13, 4, 1], tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal((0, 1, 0), (second.Place, second.LastInsert, second.RunLength));
        Assert.Equal((0, 0), (tree.LeafOf(first.Entries[0]).LastInsert, first.RunLength));

        var next = tree.LeafOf(tree.InsertNew(KeyOf(708, 64)).Entry);

        Assert.Equal((2, 1), (next.LastInsert, next.RunLength));
        tree.ExpectHeld();
    }

    // ByNumberAndName of Pair, a run inside the tree whose entries have a null in the first part, before
    // entries of the same null and later names, or in the second, before entries of greater numbers: a null
    // orders after every value of its part. The run splits at the insert point, so every leaf it fills but
    // the one of its last entry lacks room for one entry more of it, and inner nodes hold no run length.
    [Theory(Skip = RunSplit.NotImplemented)]
    [InlineData("first")]
    [InlineData("second")]
    public void A_run_with_a_null_in_either_part_of_its_key_splits_at_the_insert_point(string nullPart)
    {
        using var tree = new SplitTree(SplitSchema.Schema, "Pair", "ByNumberAndName");
        var run = new List<byte[]>();

        if (nullPart == "first")
        {
            for (var number = 1L; number <= 80; number++)
            {
                tree.InsertNew(number, "a");
            }

            for (var name = 0; name <= 80; name++)
            {
                tree.InsertNew(null, KeyOf(900_000 + name, 10));
            }

            for (var name = 1; name <= 300; name++)
            {
                run.Add(tree.InsertNew(null, KeyOf(name, 10)).Entry);
            }
        }
        else
        {
            for (var number = 1L; number <= 160; number++)
            {
                tree.InsertNew(number * SplitTree.Spacing, "a");
            }

            for (var number = 1L; number <= 300; number++)
            {
                run.Add(tree.InsertNew((5 * SplitTree.Spacing) + number, null).Entry);
            }
        }

        var held = run.Select(Convert.ToHexString).ToHashSet();
        var filled = tree.Leaves().Where(leaf => leaf.Entries.Any(entry => held.Contains(Convert.ToHexString(entry)))).ToList();
        var lastOfRun = Convert.ToHexString(run[^1]);
        var room = tree.BytesOf(run[^1]);

        Assert.True(filled.Count >= 3, $"The premise: the run fills several leaves; it lies in {filled.Count}.");

        foreach (var leaf in filled.Where(leaf => !leaf.Entries.Any(entry => Convert.ToHexString(entry) == lastOfRun)))
        {
            Assert.True(tree.LeafOf(leaf.Entries[0]).UsedBytes + room > tree.Capacity, "A leaf the run filled has room for another entry of it.");
        }

        Assert.All(tree.InnerRunLengths(), runLength => Assert.Equal(0, runLength));
        tree.ExpectHeld();
    }
}
