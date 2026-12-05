using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Reservation.LevelBoundParts;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// A leaf that is not the last and does not fit an insert that continues its run, with a run length of at
// least the threshold, splits at the insert point (docs/design/ordered-index.md, "Writes"): the first part
// holds the entries before the insert point and the new entry when they fit a leaf (form A), otherwise the
// entries before it alone (form B); the second part holds the rest and its first entry is the separator. At
// the end of the leaf that rewrites the leaf whole and the new entry starts a leaf alone. The part with the
// new entry stores its place there plus 1 and a run length of 0, the other part a cleared record. A shorter
// run splits the leaf in the middle, as any other insert does. The threshold is the leaf credit of the index,
// and 4 at least, the entries a node holds of the widest.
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
    // insert splits the leaf in the middle. The leaf is not the last, so the half that holds the new entry,
    // the second, last of its 31, stores its place there plus 1 and a run length of 0, and the first half a
    // cleared record.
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

        var (overflow, split) = tree.InsertNew(last + 30);
        var holding = tree.LeafOf(overflow);
        var first = tree.Leaves()[0];

        Assert.Equal(SplitKindEnum.Middle, split);
        Assert.Equal([31, 31, 61, 1], tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal((30, 31, 0), (holding.Place, holding.LastInsert, holding.RunLength));
        Assert.Equal((0, 0), (tree.LeafOf(first.Entries[0]).LastInsert, first.RunLength));
        tree.ExpectHeld();
    }

    // The first leaf holds 30 entries before the gap and one after it; a run of 30 in the gap fills it at the
    // threshold, and the next continuation, at the place of the last entry, splits it after the new entry:
    // 61 entries, the new one last, and the one entry after the gap alone in the second part.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_run_that_reaches_the_last_entry_of_a_full_leaf_splits_it_in_form_A_leaving_that_entry_alone()
    {
        using var tree = SplitTree.Counted(before: 30, after: 1);
        var last = 29 * SplitTree.Spacing;

        for (var insert = 1; insert <= 30; insert++)
        {
            Assert.Equal(SplitKindEnum.None, tree.InsertNew(last + insert).Kind);
        }

        var (entry, kind) = tree.InsertNew(last + 31);
        var first = tree.LeafOf(entry);
        var second = tree.Leaves()[1];

        Assert.Equal(SplitKindEnum.FormA, kind);
        Assert.Equal([61, 1, 61, 1], tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal((60, 61, 0), (first.Place, first.LastInsert, first.RunLength));
        Assert.Equal((0, 0), (tree.LeafOf(second.Entries[0]).LastInsert, second.RunLength));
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
        using var tree = SplitTree.Named(
            KeyOf(100, 10),
            KeyOf(200, 64),
            KeyOf(300, 64),
            KeyOf(400, 64),
            KeyOf(500, 64),
            KeyOf(600, 64),
            KeyOf(700, 64),
            KeyOf(800, 10),
            KeyOf(900, 10),
            KeyOf(1_000, 10));

        Assert.Equal(5, tree.Threshold);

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

    // ByName of Named, entries of 21 bytes for a text of 10, 22 for one of 11 and 75 for one of 64, threshold
    // 5. The first leaf, not the last, holds four narrow names, five wide and three narrow: 522 bytes, or 523
    // with the first name of 11 bytes. A run of six wide names after the five fills it to 972 or 973 bytes,
    // the run length at 5. The next, a seventh, and the entries before it take 984 bytes, exactly a leaf: the
    // first part holds them, the new entry last (form A). With the first name a byte wider they take 985: the
    // first part holds the entries before it alone and the second begins with it (form B).
    [Theory(Skip = RunSplit.NotImplemented)]
    [InlineData(10)]
    [InlineData(11)]
    public void The_first_part_of_a_split_at_the_insert_point_takes_the_new_entry_when_they_fill_a_leaf_exactly_and_not_a_byte_more(int firstWidth)
    {
        using var tree = SplitTree.Named(
            KeyOf(100, firstWidth),
            KeyOf(200, 10),
            KeyOf(300, 10),
            KeyOf(400, 10),
            KeyOf(500, 64),
            KeyOf(600, 64),
            KeyOf(700, 64),
            KeyOf(800, 64),
            KeyOf(900, 64),
            KeyOf(2_000, 10),
            KeyOf(2_100, 10),
            KeyOf(2_200, 10));
        byte[] filling = [];

        for (var number = 901; number <= 906; number++)
        {
            (filling, var filled) = tree.InsertNew(KeyOf(number, 64));
            Assert.Equal(SplitKindEnum.None, filled);
        }

        Assert.Equal((18, 972 + firstWidth - 10, 5), (tree.LeafOf(filling).Count, tree.LeafOf(filling).UsedBytes, tree.LeafOf(filling).RunLength));

        var (entry, kind) = tree.InsertNew(KeyOf(907, 64));
        var holding = tree.LeafOf(entry);

        if (firstWidth == 10)
        {
            Assert.Equal(SplitKindEnum.FormA, kind);
            Assert.Equal([16, 3, 1], tree.Leaves().Select(leaf => leaf.Count));
            Assert.Equal((15, 16, 0, 984), (holding.Place, holding.LastInsert, holding.RunLength, holding.UsedBytes));
        }
        else
        {
            Assert.Equal(SplitKindEnum.FormB, kind);
            Assert.Equal([15, 4, 1], tree.Leaves().Select(leaf => leaf.Count));
            Assert.Equal((0, 1, 0), (holding.Place, holding.LastInsert, holding.RunLength));
        }

        tree.ExpectHeld();
    }

    // ByPair of Paired, whose leaf credit is 2 and threshold 4 (SplitTree.Paired), entries of 32 bytes for
    // texts of 10 and 140 for texts of 64, the widest. The first leaf holds eight narrow entries, and a run of
    // five widest at its end fills it to 956 bytes at a run length of 4: the next splits it at its end. With
    // nine narrow entries a run of four fills it to 848 bytes at a run length of 3, one short, and the next
    // splits it in the middle.
    [Theory(Skip = RunSplit.NotImplemented)]
    [InlineData(4)]
    [InlineData(3)]
    public void A_run_in_an_index_whose_leaf_credit_is_below_four_splits_a_full_leaf_at_the_insert_point_at_a_run_length_of_four_and_not_of_three(int runLength)
    {
        using var tree = SplitTree.Paired(narrow: runLength == 4 ? 8 : 9);
        var head = (runLength == 4 ? 7 : 8) * SplitTree.Spacing;
        byte[] entry = [];

        Assert.Equal((4, 2), (tree.Threshold, ReservationNeed.CreditsOf(tree.Index.Layout).Leaf));

        for (var insert = 1; insert <= runLength + 1; insert++)
        {
            var key = KeyOf(head + insert, 64);

            (entry, var kind) = tree.InsertNew(key, key);
            Assert.Equal(SplitKindEnum.None, kind);
        }

        var full = tree.LeafOf(entry);

        Assert.Equal(runLength, full.RunLength);
        Assert.True(full.UsedBytes + tree.BytesOf(entry) > tree.Capacity, $"The premise: the run filled the leaf; it holds {full.UsedBytes} bytes.");

        var next = KeyOf(head + runLength + 2, 64);
        var expected = runLength == 4 ? SplitKindEnum.AtTheEnd : SplitKindEnum.Middle;

        Assert.Equal(expected, tree.InsertNew(next, next).Kind);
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
