using System.Globalization;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Reservation.LevelBoundParts;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// Every copy a remove, a rewrite or a merge writes stores a cleared record, and a rewrite never splits at
// the insert point: it splits in the middle when its new bytes do not fit, as any change does
// (docs/design/ordered-index.md, "Writes"). So the churn pattern, each indexed text moved to the same text
// with a mark appended, is never taken for a run, in either order a publication gives its changes: in a
// single write the remove of x clears the record before the next moved text arrives, and in a write batch,
// where every insert comes before every remove, x + 1 still lies between x moved and x + 1 moved.
public sealed class ClearedRecordTests
{
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_remove_clears_the_record_of_the_leaf_it_copies()
    {
        using var tree = SplitTree.Counted(before: 20, after: 10);
        var last = 19 * SplitTree.Spacing;
        var run = new List<byte[]>();

        for (var insert = 1; insert <= 5; insert++)
        {
            run.Add(tree.InsertNew(last + insert).Entry);
        }

        Assert.Equal(4, tree.LeafOf(run[^1]).RunLength);

        tree.Remove(run[0]);

        var removed = tree.LeafOf(run[^1]);
        var next = tree.LeafOf(tree.InsertNew(last + 6).Entry);

        Assert.Equal((0, 0), (removed.LastInsert, removed.RunLength));
        Assert.Equal((25, 0), (next.LastInsert, next.RunLength));
    }

    // A run in one of two leaves and a remove from the second that leaves it below a quarter of a leaf, so
    // that it merges with its neighbour, the first; the merged leaf holds the run and a cleared record, and
    // the next entry of the run starts the count again. The record of the leaf without the run is cleared, and
    // the run is in the first leaf in one row and in the second in the other, so that a merged leaf that kept
    // the record of either leaf it copies fails a row.
    // - The neighbour held the run: the first leaf holds 20 entries and then a run of five, the second 16.
    // - The leaf removed from held it: the first leaf holds 25 entries, the second 7 and then a run of five.
    // Both leaves start full. The second is emptied first, and merges with nothing while the first is full,
    // as the two together do not fit three quarters of a leaf, 738 bytes; the first then, which stays above a
    // quarter of a leaf, 246. The remove of the first entry of the second leaves it 15 entries, 240 bytes, or
    // 11, 176, and the two leaves 640 bytes or 576.
    [Theory(Skip = RunSplit.NotImplemented)]
    [InlineData("the neighbour")]
    [InlineData("the leaf removed from")]
    public void A_merge_clears_the_record_of_the_leaf_it_writes_whichever_leaf_held_the_run(string heldBy)
    {
        var neighbour = heldBy == "the neighbour";
        var (first, second, runLength) = neighbour ? (20, 16, 5) : (25, 7, 5);
        using var tree = SplitTree.Counted(before: 61, after: 0);
        var last = (neighbour ? first - 1 : 61 + second - 1) * SplitTree.Spacing;
        byte[] run = [];

        foreach (var entry in tree.Leaves()[1].Entries.Skip(second))
        {
            tree.Remove(entry);
        }

        foreach (var entry in tree.Leaves()[0].Entries.Skip(first))
        {
            tree.Remove(entry);
        }

        for (var insert = 1; insert <= runLength; insert++)
        {
            run = tree.InsertNew(last + insert).Entry;
        }

        int[] counts = neighbour ? [first + runLength, second, 1] : [first, second + runLength, 1];

        Assert.Equal(counts, tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal(runLength - 1, tree.LeafOf(run).RunLength);

        tree.Remove(tree.Leaves()[1].Entries[0]);

        Assert.Equal([first + second + runLength - 1, 1], tree.Leaves().Select(leaf => leaf.Count));

        var merged = tree.LeafOf(run);
        var next = tree.LeafOf(tree.InsertNew(last + runLength + 1).Entry);

        Assert.Equal((0, 0), (merged.LastInsert, merged.RunLength));
        Assert.Equal((merged.Place + 2, 0), (next.LastInsert, next.RunLength));
        tree.ExpectHeld();
    }

    // ByName of Named: the first leaf, not the last, holds 20 names of 10 bytes, 21 with the offset, and a run
    // of 18 names of 20 bytes, 31, from a cleared record: 978 bytes, run length 5, the threshold, its last
    // insert at the end of the leaf. A rename of a name of the run in capitals keeps its bytes, and the copy
    // stores a cleared record; so the next name of the run, which does not fit, splits the leaf in the middle,
    // 22 entries and 17, where a run at the threshold would have split it at its end.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_rewrite_clears_the_record_of_the_leaf_it_copies()
    {
        using var tree = SplitTree.Named([.. Enumerable.Range(0, 20).Select(number => KeyOf(number * SplitTree.Spacing, 10))]);
        var run = new List<byte[]>();

        for (var number = 1; number <= 18; number++)
        {
            run.Add(tree.InsertNew(NameOf(19_000 + number, "i")).Entry);
        }

        Assert.Equal((38, 38, 5), (tree.LeafOf(run[^1]).Count, tree.LeafOf(run[^1]).LastInsert, tree.LeafOf(run[^1]).RunLength));

        tree.Rewrite(tree.RewriteOf(run[0], NameOf(19_001, "I")));

        var rewritten = tree.LeafOf(run[^1]);

        Assert.Equal((38, 0, 0), (rewritten.Count, rewritten.LastInsert, rewritten.RunLength));
        Assert.Equal(SplitKindEnum.Middle, tree.InsertNew(NameOf(19_019, "i")).Kind);
        Assert.Equal([22, 17, 1], tree.Leaves().Select(leaf => leaf.Count));
        tree.ExpectHeld();
    }

    // ByName of Named: the first leaf, not the last, holds 20 names of 10 bytes, 21 with the offset, then ten
    // names of 20 bytes, 31, inserted in descending order, which never count a run, and in front of them a run
    // of eight more: 978 bytes, run length 5, the threshold, LastInsert 28, the place of the first of the ten,
    // where the next entry of the run would go. A rename of that name to dotless i in place of each i, the
    // same name without case and 10 bytes longer in UTF-8, does not fit: the leaf splits in the middle, 22
    // entries and 16, not at the place of the rewritten entry, 29 and 9, and both parts store cleared records.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_rewrite_at_the_place_a_run_would_continue_that_does_not_fit_splits_the_leaf_in_the_middle()
    {
        using var tree = SplitTree.Named([.. Enumerable.Range(0, 20).Select(number => KeyOf(number * SplitTree.Spacing, 10))]);
        byte[] after = [];

        for (var number = 19_510; number > 19_500; number--)
        {
            after = tree.InsertNew(NameOf(number, "i")).Entry;
        }

        for (var number = 19_001; number <= 19_008; number++)
        {
            tree.InsertNew(NameOf(number, "i"));
        }

        var full = tree.LeafOf(after);

        Assert.Equal((38, 978, 28, 5), (full.Count, full.UsedBytes, full.LastInsert, full.RunLength));
        Assert.Equal(full.LastInsert, full.Place);

        var wider = tree.RewriteOf(after, NameOf(19_501, "\u0131"));

        tree.Rewrite(wider);

        var second = tree.LeafOf(wider);
        var first = tree.Leaves()[0];

        Assert.Equal([22, 16, 1], tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal((0, 0), (second.LastInsert, second.RunLength));
        Assert.Equal((0, 0), (tree.LeafOf(first.Entries[0]).LastInsert, first.RunLength));
        tree.ExpectHeld();
    }

    // ByLogin of Member, 400 logins in the order of their identities; the first 300 move to the login with
    // the mark of the churn appended, each in a single write, an insert and a remove, or all in one write
    // batch, every insert before every remove. No insert splits a leaf at the insert point, and no leaf an
    // insert writes counts a run.
    [Theory(Skip = RunSplit.NotImplemented)]
    [InlineData("single writes")]
    [InlineData("one write batch")]
    public void The_churn_pattern_is_never_taken_for_a_run_in_either_order_of_its_changes(string publication)
    {
        using var tree = new SplitTree(SplitSchema.Schema, "Member", "ByLogin");
        var logins = new List<byte[]>();

        for (var id = 1; id <= 400; id++)
        {
            logins.Add(tree.InsertNew(LoginOf(id), "region-01").Entry);
        }

        var splits = new List<SplitKindEnum>();

        void InsertMoved(int id)
        {
            var (entry, kind) = tree.InsertNew(LoginOf(id) + "~moved", "region-01");

            splits.Add(kind);
            Assert.Equal(0, tree.LeafOf(entry).RunLength);
        }

        if (publication == "single writes")
        {
            for (var id = 1; id <= 300; id++)
            {
                InsertMoved(id);
                tree.Remove(logins[id - 1]);
            }
        }
        else
        {
            for (var id = 1; id <= 300; id++)
            {
                InsertMoved(id);
            }

            foreach (var login in logins.Take(300))
            {
                tree.Remove(login);
            }
        }

        Assert.Contains(SplitKindEnum.Middle, splits);
        Assert.DoesNotContain(splits, SplitWatch.AtTheInsertPoint);
        tree.ExpectHeld();
    }

    // A name of 20 bytes in UTF-8 when the letter given takes one: the number in ten digits and ten of the
    // letter.
    private static string NameOf(long number, string letter) =>
        number.ToString("D10", CultureInfo.InvariantCulture) + string.Concat(Enumerable.Repeat(letter, 10));

    private static string LoginOf(int id) => "user-" + id.ToString("D8", CultureInfo.InvariantCulture);
}
