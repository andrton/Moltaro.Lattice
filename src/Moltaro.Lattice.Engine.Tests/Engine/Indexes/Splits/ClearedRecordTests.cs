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

    // The first leaf holds 20 entries and then a run of five, the second 16 entries; a remove leaves the
    // second below a quarter of a leaf, and it merges with the first. The merged leaf holds the run and a
    // cleared record.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_merge_clears_the_record_of_the_leaf_it_writes_whichever_leaf_held_the_run()
    {
        using var tree = SplitTree.Counted(before: 20, after: 0);
        var last = 19 * SplitTree.Spacing;
        byte[] run = [];

        foreach (var entry in tree.Leaves()[1].Entries.Skip(16))
        {
            tree.Remove(entry);
        }

        for (var insert = 1; insert <= 5; insert++)
        {
            run = tree.InsertNew(last + insert).Entry;
        }

        Assert.Equal([25, 16, 1], tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal(4, tree.LeafOf(run).RunLength);

        tree.Remove(tree.Leaves()[1].Entries[0]);

        var merged = tree.LeafOf(run);
        var next = tree.LeafOf(tree.InsertNew(last + 6).Entry);

        Assert.Equal([40, 1], tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal((0, 0), (merged.LastInsert, merged.RunLength));
        Assert.Equal((26, 0), (next.LastInsert, next.RunLength));
        tree.ExpectHeld();
    }

    // ByName of Named: the first leaf holds 20 names of 10 bytes, 21 with the offset, and a run of 18 names of
    // 20 bytes, 31, from a cleared record: 978 bytes, run length 5, the threshold. A rename of a name of the
    // run in capitals keeps its bytes and clears the record of the copy. A rename of the last name of the run
    // to dotless i in place of each i, the same name without case and 10 bytes longer in UTF-8, does not fit:
    // the leaf splits in the middle, 22 entries and 16, not at the place of the rewritten entry, and both
    // parts hold cleared records.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void A_rewrite_clears_the_record_and_never_splits_a_leaf_at_the_insert_point()
    {
        using var tree = new SplitTree(SplitSchema.Schema, "Named", "ByName");
        var run = new List<byte[]>();

        for (var number = 0; number <= 46; number++)
        {
            tree.InsertNew(KeyOf(number * SplitTree.Spacing, 10));
        }

        foreach (var entry in tree.Leaves()[0].Entries.Skip(20))
        {
            tree.Remove(entry);
        }

        for (var number = 1; number <= 18; number++)
        {
            run.Add(tree.InsertNew(NameOf(19_000 + number, "i")).Entry);
        }

        Assert.Equal([38, 1], tree.Leaves().Select(leaf => leaf.Count));
        Assert.Equal(5, tree.LeafOf(run[^1]).RunLength);

        tree.Rewrite(tree.RewriteOf(run[0], NameOf(19_001, "I")));

        var rewritten = tree.LeafOf(run[^1]);

        Assert.Equal((38, 0, 0), (rewritten.Count, rewritten.LastInsert, rewritten.RunLength));

        var wider = tree.RewriteOf(run[^1], NameOf(19_018, "ı"));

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
