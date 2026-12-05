using System.Text;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Storage.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.Reservation.LevelBoundParts;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Reservation;

// The reservation of an index for the changes prepared and not published, a write batch among them, is
// bounded level by level (docs/design/ordered-index.md, "The reservation"): from a tree at a moment when
// nothing waited on it, p inserts and q removes, published in any order, take at most
//
//   p + 2 (s0 + s1 + ...) + 2 q
//
// nodes, where sj is the most splits level j, from the leaves up, can make: an insert that splits s levels
// takes 2 s + 1 nodes, and a remove at most two, a merged leaf and the copy of its parent. A node can split
// only when it may not fit the widest of its items, and a node a publication makes takes a number of
// inserts first, the credit of its kind: so an inner level j, which gets kj inserts, the separators the
// splits below send up above them, makes at most
//
//   sj = min(kj, (progress of level j + kj) / (credit + 1))
//
// splits. A leaf may also split at the insert point, once a run of at least its credit continues in it, and
// an insert that does not split adds at most one to the bytes of a leaf and one to its run, so the leaves,
// which get the p entries, make at most
//
//   s0 = min(p, (progress of the leaves + 2 p) / (credit + 2))
//
// splits. The progress of a level is what its nodes at the start have made of their credits, a leaf its run
// length up to the credit beside what its bytes give, the last leaf counted twice and twice the credit of a
// leaf more for each remove (ReservationNeed.Splits). They retire at most p + s0 + s1 + ... + q (H + 1)
// nodes, H one more than the levels that split, or the height at the start if more. These bounds are the
// tests' own, ReservationNeed.NodesBound and ReservationNeed.PlacesBound, counted from the nodes of the
// tree at the start.
//
// What a publication takes and retires is read from the arena of the index, not from the pool
// (LevelBoundParts.TakenSince). The test works the parts themselves, as TreeShapeTests does: the arena, the
// retired list and one index, of a fixed part of 16 bytes, of one text part or of two, whose credits are 29,
// 5 and 2 at a leaf, or of three, whose leaf has none, with texts of one width or of several. Each case
// builds a tree of the size it gives, change by change, and from there publishes its changes one at a time,
// checking both bounds after each: random keys; ascending keys, which append leaves; keys spread among the
// full leaves of ascending ones, which split leaves the most at first; the widest entries put each into the
// fullest leaf, which keep splitting leaves; and removes that merge leaves and empty the tree; through splits
// of the root and the growth of the height by several levels.
//
// The splits at the insert point have cases of their own, published one at a time from a tree with nothing
// waiting as well: runs at the end of a leaf and in front of the entries of a leaf, interleaved runs, a run
// that turns random and back, descending entries after a run that filled a leaf, the churn pattern in the
// order of single writes and in that of a write batch, rewrites, and removes that merge the leaves runs left;
// and, built by hand in an index of two widths, a split in form A, one in form B before entries of the leaf,
// and one at the end of a leaf, each of which the test states occurred (SplitWatch).
//
// Beside them: the bounds the pool counts, from the progress of the levels it keeps as the tree publishes and
// replaces nodes, are those the test counts from the nodes; a reservation withdrawn with nothing else waiting
// gives back what it took and the standing reserve with it.
public sealed class LevelBoundTests
{
    // The entity type and its index, the pattern of the keys and of the removes, the seed, the entries of the
    // tree built first, the inserts and the removes counted, the widths of the texts of the entries built
    // first and of those inserted, and what the changes do to the height of the tree, which the case asserts
    // so that it is known to reach what it is for: grows by two levels or more, splits the root, or falls.
    public static IEnumerable<TheoryDataRow<string, string, string, int, int, int, int, string, string, string>> Cases =>
    [
        new("Counted", "ByNumber", "random", 1, 0, 3_000, 0, "-", "-", "grows"),
        new("Paired", "ByFirst", "ascending", 2, 0, 6_000, 0, "mixed", "mixed", "grows"),
        new("Counted", "ByNumber", "random", 3, 61, 200, 0, "-", "-", "splits"),
        new("Paired", "ByPair", "spread", 4, 3_000, 2_000, 2_000, "narrow", "wide", "any"),
        new("Paired", "ByFirst", "fullest", 5, 1_000, 3_000, 0, "narrow", "wide", "grows"),
        new("Counted", "ByNumber", "merging", 6, 6_000, 0, 5_000, "-", "-", "falls"),
        new("Tripled", "ByAll", "merging", 7, 2_000, 1_000, 3_000, "mixed", "wide", "falls"),
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    public void Publications_from_a_tree_with_nothing_waiting_take_and_retire_no_more_nodes_than_the_bounds_by_levels(string entityType, string indexName, string pattern, int seed, int baseEntries, int inserts, int removes, string baseWidth, string insertWidth, string shape)
    {
        var schema = entityType == "Paired" ? Paired : IndexSchema.Utf8;
        using var item = new RootArena(schema, entityType);
        using var roots = new RootArena(schema, entityType);
        var retired = new RetiredMemory(new ReadEpochs(new object()), item.Arena, new RootTable(new MemoryBudget(), pageLimit: null));
        Assert.True(item.EntityType.TryGetIndex(indexName, out var definition));
        var index = SecondaryIndex.Open(definition, item.Layout, item.Arena, retired);
        var random = new Random(seed);
        var held = new List<(byte[] Entry, long Number)>();
        var identity = 1u;

        for (var built = 0; built < baseEntries; built++)
        {
            var number = pattern == "random" ? random.Next(100_000) : built * 10L;
            var entry = EntryOf(roots, index, new RootHandle(1, identity++), KeyOf(number, WidthOf(baseWidth, random)), random);

            Assert.True(index.Tree.TryReserve(inserts: 1, removes: 0));
            index.Tree.Insert(entry);
            held.Add((entry, number));
            retired.Drain();
        }

        var start = ReservationNeed.NodesOf(index);
        var height = index.Tree.Height;
        var largest = held.Count == 0 ? 0 : held.Max(entry => entry.Number);

        // The removes of merging go through the entries in the order of their keys, so that leaves empty one
        // after another; the others take a held entry at random.
        if (pattern == "merging")
        {
            held.Sort((first, second) => first.Number.CompareTo(second.Number));
        }

        var before = item.Arena.Counters;
        var (inserted, removed) = (0, 0);
        var (lowest, highest) = (height, height);

        while (inserted < inserts || (removed < removes && held.Count > 0))
        {
            var insertsNext = inserted < inserts && (removed >= removes || held.Count == 0 || random.Next(2) == 0);

            if (insertsNext)
            {
                var key = pattern switch
                {
                    "random" => KeyOf(random.Next(100_000), WidthOf(insertWidth, random)),
                    "spread" => KeyOf((random.Next(baseEntries) * 10L) + 5, WidthOf(insertWidth, random)),
                    "fullest" => AfterTheFirstOfTheFullestLeaf(index),
                    _ => KeyOf(largest + ((inserted + 1) * 10L), WidthOf(insertWidth, random)),
                };
                var entry = EntryOf(roots, index, new RootHandle(1, identity++), key, random);

                Assert.True(index.Tree.TryReserve(inserts: 1, removes: 0));
                index.Tree.Insert(entry);
                held.Add((entry, 0));
                inserted++;
            }
            else
            {
                var place = pattern == "merging" ? 0 : random.Next(held.Count);

                Assert.True(index.Tree.TryReserve(inserts: 0, removes: 1));
                index.Tree.Remove(held[place].Entry);
                held.RemoveAt(place);
                removed++;
            }

            lowest = Math.Min(lowest, index.Tree.Height);
            highest = Math.Max(highest, index.Tree.Height);

            var (taken, retiredNodes) = TakenSince(item.Arena, index.Layout, before);
            var nodesBound = ReservationNeed.NodesBound(index.Layout, start, inserted, removed);
            var placesBound = ReservationNeed.PlacesBound(index.Layout, start, inserted, removed);

            Assert.True(taken <= nodesBound, $"{indexName}, {pattern}, seed {seed}: {inserted} inserts and {removed} removes from height {height} took {taken} nodes, above {nodesBound}.");
            Assert.True(retiredNodes <= placesBound, $"{indexName}, {pattern}, seed {seed}: {inserted} inserts and {removed} removes from height {height} retired {retiredNodes} nodes, above {placesBound}.");
        }

        switch (shape)
        {
            case "grows":
                Assert.True(highest >= height + 2, $"The changes raised the tree from {height} levels to {highest} only.");
                break;

            case "splits":
                Assert.True(highest > height, $"The changes did not split the root of a tree of {height} levels.");
                break;

            case "falls":
                Assert.True(lowest < height, $"The removes did not lower the tree of {height} levels.");
                break;
        }
    }

    // The pool counts the bounds from the progress of each level, which it keeps as the tree publishes and
    // replaces nodes (NodePool.Bounds): at every tree that inserts and removes of random keys leave, through
    // splits, merges, a tree emptied and one grown again, the credits of the pool are those of the test and
    // its bounds those the test counts from the nodes, for every count of changes.
    [Theory(Skip = RunSplit.NotImplemented)]
    [InlineData("Counted", "ByNumber", 29, 19)]
    [InlineData("Paired", "ByFirst", 5, 5)]
    [InlineData("Paired", "ByPair", 2, 2)]
    [InlineData("Tripled", "ByAll", 0, 1)]
    public void Bounds_of_the_pool_are_the_bounds_by_levels_of_the_tree_it_keeps_through_inserts_and_removes(string entityType, string indexName, int leafCredit, int innerCredit)
    {
        var schema = entityType == "Paired" ? Paired : IndexSchema.Utf8;
        using var item = new RootArena(schema, entityType);
        using var roots = new RootArena(schema, entityType);
        var retired = new RetiredMemory(new ReadEpochs(new object()), item.Arena, new RootTable(new MemoryBudget(), pageLimit: null));
        Assert.True(item.EntityType.TryGetIndex(indexName, out var definition));
        var index = SecondaryIndex.Open(definition, item.Layout, item.Arena, retired);
        var random = new Random(17);
        var held = new List<byte[]>();
        var identity = 1u;
        var differ = new List<string>();

        Assert.Equal((leafCredit, innerCredit), ReservationNeed.CreditsOf(index.Layout));
        Assert.Equal((leafCredit, innerCredit), index.Tree.Credits);

        // Grows with three inserts to a remove, empties the tree, and grows it again.
        foreach (var (changes, removesOf4) in new[] { (2_500, 1), (int.MaxValue, 4), (1_500, 1) })
        {
            for (var change = 0; change < changes && (removesOf4 < 4 || held.Count > 0); change++)
            {
                if (held.Count == 0 || random.Next(4) >= removesOf4)
                {
                    var entry = EntryOf(roots, index, new RootHandle(1, identity++), KeyOf(random.Next(100_000), WidthOf("mixed", random)), random);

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

                retired.Drain();

                if (change % 61 == 0 || held.Count < 3)
                {
                    CompareBounds(index, differ);
                }
            }

            CompareBounds(index, differ);
        }

        Assert.Empty(differ);
    }

    // With nothing else waiting, a withdrawal gives back what the reservation took and the standing reserve
    // with it (docs/design/ordered-index.md, "The standing reserve"): the pool, topped up to the reserve, the
    // need of one change of key at the tree, holds no node afterwards.
    [Fact]
    public void Reservation_withdrawn_gives_back_exactly_what_it_took()
    {
        using var item = new RootArena(IndexSchema.Utf8, "Counted");
        var retired = new RetiredMemory(new ReadEpochs(new object()), item.Arena, new RootTable(new MemoryBudget(), pageLimit: null));
        Assert.True(item.EntityType.TryGetIndex("ByNumber", out var definition));
        var index = SecondaryIndex.Open(definition, item.Layout, item.Arena, retired);

        for (var number = 0L; number < 500; number++)
        {
            Assert.True(index.Tree.TryReserve(inserts: 1, removes: 0));
            index.Tree.Insert(IndexEntries.EntryOf(item, index, new RootHandle(1, (uint)number + 1), number));
            index.Tree.TopUp();
            retired.Drain();
        }

        foreach (var (inserts, removes) in new[] { (1, 0), (0, 1), (1, 1), (2_000, 300) })
        {
            index.Tree.TopUp();

            var before = item.Arena.Counters;
            var least = index.Layout.LeastSeparators;
            var room = Math.Max(0, least - index.Tree.Nodes()[0].Items.Count);
            var reserve = ReservationNeed.OfOneChangeOfKey(index.Tree.Height, room, least) * index.Layout.NodeBytes;

            Assert.Equal(reserve, before.PreparedBytes);

            Assert.True(index.Tree.TryReserve(inserts, removes));
            index.Tree.Release(inserts, removes);

            var after = item.Arena.Counters;

            Assert.Equal((before.LiveBytes, 0L, before.RetiredBytes), (after.LiveBytes, after.PreparedBytes, after.RetiredBytes));
        }
    }

    // The entity type and its index, the pattern, the seed, the entries of the tree built first, in the order
    // of their keys, Spacing apart, of texts of 12 bytes, two of them letters, and the changes counted:
    // inserts, or for the churn pairs of an insert and a remove. The entries of runs are of texts of 64 bytes,
    // so that a text index has two widths.
    public static IEnumerable<TheoryDataRow<string, string, string, int, int, int>> RunCases =>
    [
        new("Counted", "ByNumber", "runs", 11, 1_000, 2_000),
        new("Counted", "ByNumber", "interleaved", 12, 1_000, 2_000),
        new("Paired", "ByFirst", "turning", 13, 600, 1_500),
        new("Counted", "ByNumber", "descending", 14, 1_000, 1_600),
        new("Counted", "ByNumber", "churn in single writes", 15, 2_000, 1_000),
        new("Paired", "ByFirst", "churn in one write batch", 16, 2_000, 1_000),
        new("Cased", "ByFirst", "rewrites", 17, 600, 1_500),
        new("Counted", "ByNumber", "merging after runs", 18, 1_000, 1_600),
    ];

    [Theory(Skip = RunSplit.NotImplemented)]
    [MemberData(nameof(RunCases))]
    public void Publications_of_runs_from_a_tree_with_nothing_waiting_take_and_retire_no_more_nodes_than_the_bounds_by_levels(string entityType, string indexName, string pattern, int seed, int baseEntries, int changes)
    {
        using var publications = new Publications(entityType, indexName);
        var random = new Random(seed);
        var built = new List<byte[]>();

        for (var number = 0L; number < baseEntries; number++)
        {
            built.Add(publications.Insert(number * Publications.Spacing, 12));
        }

        // The base entries runs start after, each once, in an order of the seed.
        var heads = Enumerable.Range(0, baseEntries).Select(number => number * Publications.Spacing).ToArray();

        random.Shuffle(heads);
        publications.Start();

        switch (pattern)
        {
            case "runs":
                Runs(publications, heads, length: 60, changes);
                break;

            case "interleaved":
                Interleaved(publications, heads.Take(8).ToArray(), random, changes);
                break;

            case "turning":
                Turning(publications, heads[0], random, baseEntries, changes);
                break;

            case "descending":
                Descending(publications, heads, changes);
                break;

            case "churn in single writes":
                for (var pair = 0; pair < changes; pair++)
                {
                    publications.Insert((pair * Publications.Spacing) + 5, 12);
                    publications.Remove(built[pair]);
                }

                break;

            case "churn in one write batch":
                for (var pair = 0; pair < changes; pair++)
                {
                    publications.Insert((pair * Publications.Spacing) + 5, 12);
                }

                foreach (var entry in built.Take(changes))
                {
                    publications.Remove(entry);
                }

                break;

            case "rewrites":
                Rewrites(publications, heads, built, random, changes);
                break;

            case "merging after runs":
                var run = Runs(publications, heads, length: 40, changes);
                var peak = publications.Leaves;

                for (var place = run.Count - 1; place >= 0; place--)
                {
                    publications.Remove(run[place]);
                }

                Assert.True(publications.Leaves < peak, $"The premise: the removes merge the leaves the runs left; {peak} leaves before them, {publications.Leaves} after.");
                break;
        }

        var atTheInsertPoint = publications.Kinds.Count(SplitWatch.AtTheInsertPoint);

        if (pattern.StartsWith("churn", StringComparison.Ordinal))
        {
            Assert.Equal(0, atTheInsertPoint);
        }
        else
        {
            Assert.True(atTheInsertPoint > 0, $"The premise: {pattern} splits leaves at the insert point; none did.");
        }
    }

    // ByFirst of Paired, threshold 5, entries of 21 bytes for a text of 10 and 75 for one of 64, built in
    // the order of their keys into three leaves before the last, each full, then emptied of the entries after
    // what a run needs, which clears its record. A run of seven wide entries into the first, a narrow entry,
    // six wide, three narrow (as in InsertPointSplitTests), splits it in form B before its three narrow ones;
    // a run of eight into the gap after the tenth of twenty narrow entries splits in form A; a run of ten at
    // the end of twelve narrow entries splits at the end of the leaf.
    [Fact(Skip = RunSplit.NotImplemented)]
    public void Splits_at_the_insert_point_in_form_A_in_form_B_and_at_the_end_of_a_leaf_take_no_more_than_the_bounds_by_levels()
    {
        using var publications = new Publications("Paired", "ByFirst");
        var emptied = new List<byte[]>();

        publications.Insert(100, 10);

        for (var number = 200; number <= 700; number += 100)
        {
            publications.Insert(number, 64);
        }

        foreach (var number in new[] { 800, 900, 1_000 })
        {
            publications.Insert(number, 10);
        }

        for (var number = 2_000; number <= 2_500; number += 100)
        {
            emptied.Add(publications.Insert(number, 64));
        }

        for (var place = 1; place <= 46; place++)
        {
            var entry = publications.Insert(10_000 + (place * 100), 10);

            if (place > 20)
            {
                emptied.Add(entry);
            }
        }

        for (var place = 1; place <= 46; place++)
        {
            var entry = publications.Insert(20_000 + (place * 100), 10);

            if (place > 12)
            {
                emptied.Add(entry);
            }
        }

        publications.Insert(30_000, 10);

        foreach (var entry in emptied)
        {
            publications.Remove(entry);
        }

        Assert.Equal([10, 20, 12, 1], publications.LeafCounts());

        publications.Start();

        for (var number = 701; number <= 707; number++)
        {
            publications.Insert(number, 64);
        }

        for (var number = 11_001; number <= 11_008; number++)
        {
            publications.Insert(number, 64);
        }

        for (var number = 21_201; number <= 21_210; number++)
        {
            publications.Insert(number, 64);
        }

        Assert.Equal(1, publications.Kinds.Count(kind => kind == SplitKindEnum.FormB));
        Assert.Equal(1, publications.Kinds.Count(kind => kind == SplitKindEnum.FormA));
        Assert.Equal(1, publications.Kinds.Count(kind => kind == SplitKindEnum.AtTheEnd));
    }

    // The bounds of the pool at the tree as it is against those the test counts from its nodes, for counts of
    // inserts and removes from none to many; each that differs is added to the list.
    private static void CompareBounds(SecondaryIndex index, List<string> differ)
    {
        var nodes = ReservationNeed.NodesOf(index);

        foreach (var inserts in new[] { 0, 1, 2, 7, 64, 1_000, 10_000 })
        {
            foreach (var removes in new[] { 0, 1, 3, 1_000 })
            {
                var pool = index.Tree.BoundsOf(inserts, removes);
                var counted = (ReservationNeed.NodesBound(index.Layout, nodes, inserts, removes), ReservationNeed.PlacesBound(index.Layout, nodes, inserts, removes));

                if (pool != counted)
                {
                    differ.Add($"height {index.Tree.Height}, {nodes.Count} nodes, {inserts} inserts, {removes} removes: the pool counts {pool}, the test {counted}");
                }
            }
        }
    }

    // The width of a text of an entry: 10 bytes, narrow; 64, wide, the widest an entry holds a copy of; or
    // any between, mixed. Unused for Counted.
    private static int WidthOf(string width, Random random) => width switch
    {
        "narrow" => 10,
        "wide" => IndexSchema.TextCopyLimit,
        _ => random.Next(10, IndexSchema.TextCopyLimit + 1),
    };

    // For the index ByFirst: the widest key that follows the first entry of the fullest leaf, so that the
    // entry of it lies in that leaf, or at the start of the next one. A leaf that may not fit the widest
    // entry comes first, then the one under the parent that holds the most bytes, then the one that holds
    // the most itself, so that the splits of the leaves go up to the fullest inner nodes.
    private static string AfterTheFirstOfTheFullestLeaf(SecondaryIndex index)
    {
        var offset = IndexLayout.OffsetBytes;
        var capacity = index.Layout.PayloadBytes - NodeHeader.Size;
        var widest = index.Layout.WidestEntryBytes + offset;
        var leaves = new List<(int Bytes, int ParentBytes, byte[] First)>();
        var parentBytes = 0;

        // The walk lists a node before its children, so the last node of level 1 before a leaf is its parent.
        foreach (var (level, items, _) in index.Tree.Nodes())
        {
            var bytes = items.Sum(item => item.Length + offset);

            if (level == 1)
            {
                parentBytes = bytes;
            }
            else if (level == 0)
            {
                leaves.Add((bytes, parentBytes, items[0]));
            }
        }

        var fullest = leaves.MaxBy(leaf => (leaf.Bytes + widest > capacity ? 1 : 0, leaf.ParentBytes, leaf.Bytes));
        var first = fullest.First.AsSpan(IndexLayout.IdentityBytes + index.Layout.NullBitmapBytes);
        var text = Encoding.UTF8.GetString(first.Slice(1, first[0]));

        return text.PadRight(IndexSchema.TextCopyLimit, 'y');
    }

    // Runs of the length given, each after the next of the heads, until the inserts given; returns their
    // entries in the order of the inserts.
    private static List<byte[]> Runs(Publications publications, long[] heads, int length, int inserts)
    {
        var run = new List<byte[]>();

        for (var head = 0; run.Count < inserts; head++)
        {
            for (var step = 1; step <= length && run.Count < inserts; step++)
            {
                run.Add(publications.Insert(heads[head] + step, 64));
            }
        }

        return run;
    }

    // A run after each of the heads given, the next insert going to one of them at random.
    private static void Interleaved(Publications publications, long[] heads, Random random, int inserts)
    {
        var next = new long[heads.Length];

        for (var insert = 0; insert < inserts; insert++)
        {
            var head = random.Next(heads.Length);

            next[head]++;
            publications.Insert(heads[head] + next[head], 64);
        }
    }

    // One run after the head, 30 of its entries at a time with 15 keys at random between, which may land
    // anywhere: the run turns random and back where it was.
    private static void Turning(Publications publications, long head, Random random, int baseEntries, int inserts)
    {
        var next = 0L;

        for (var insert = 0; insert < inserts; insert++)
        {
            if (insert % 45 < 30)
            {
                next++;
                publications.Insert(head + next, 64);
            }
            else
            {
                publications.Insert((random.Next(baseEntries) * Publications.Spacing) + random.Next(1, (int)Publications.Spacing), 64);
            }
        }
    }

    // After each head a run of 40, then 40 entries that descend from the end of its gap: the first of them
    // follows the run, each later one lands in front of the one before.
    private static void Descending(Publications publications, long[] heads, int inserts)
    {
        var insert = 0;

        for (var head = 0; insert < inserts; head++)
        {
            for (var step = 1; step <= 40 && insert < inserts; step++, insert++)
            {
                publications.Insert(heads[head] + step, 64);
            }

            for (var step = 1; step <= 40 && insert < inserts; step++, insert++)
            {
                publications.Insert(heads[head] + Publications.Spacing - step, 64);
            }
        }
    }

    // Runs of 20, each after the next of the heads; a third of their entries are rewritten in capitals at
    // once, and after each run one entry built first, each at most once. The rewrites are not counted among
    // the inserts given.
    private static void Rewrites(Publications publications, long[] heads, List<byte[]> built, Random random, int inserts)
    {
        var insert = 0;

        for (var head = 0; insert < inserts; head++)
        {
            for (var step = 1; step <= 20 && insert < inserts; step++, insert++)
            {
                var number = heads[head] + step;
                var entry = publications.Insert(number, 64);

                if (random.Next(3) == 0)
                {
                    publications.Rewrite(entry, KeyOf(number, 64).ToUpperInvariant());
                }
            }

            // The heads are the base entries in an order of the seed, each once, and so are the entries
            // rewritten here: the one of the head the next run starts after.
            var rewritten = (int)(heads[head + 1] / Publications.Spacing);

            publications.Rewrite(built[rewritten], KeyOf(heads[head + 1], 12).ToUpperInvariant());
        }
    }

    // An index of a test schema over an arena of its own, its roots in a second, and its changes. Before Start
    // each change is reserved alone, published, and what it retired drained; from Start on, each is reserved
    // alone with nothing else waiting and published, nothing drained, and after each what the publications
    // took and retired since Start is held against the bounds by levels of what they published, counted from
    // the nodes at Start; what each insert did to its leaf is kept (SplitWatch). A rewrite is reserved and
    // counted as an insert.
    private sealed class Publications : IDisposable
    {
        // The distance between the numbers of the keys of the entries built first, which leaves room for runs
        // between two of them.
        public const long Spacing = 10_000;

        private readonly RootArena _item;

        private readonly RootArena _roots;

        private readonly RetiredMemory _retired;

        // The texts of an entry beside its key (LevelBoundParts.EntryOf).
        private readonly Random _random = new(1);

        private uint _identity = 1;

        private bool _started;

        private List<(int Level, int Bytes, int RunLength)> _start = [];

        private ArenaCounters _before;

        private (int Inserts, int Removes) _published;

        public Publications(string entityType, string indexName)
        {
            var schema = entityType is "Paired" or "Cased" ? Paired : IndexSchema.Utf8;

            _item = new RootArena(schema, entityType);
            _roots = new RootArena(schema, entityType);
            _retired = new RetiredMemory(new ReadEpochs(new object()), _item.Arena, new RootTable(new MemoryBudget(), pageLimit: null));
            Assert.True(_item.EntityType.TryGetIndex(indexName, out var definition));
            Index = SecondaryIndex.Open(definition, _item.Layout, _item.Arena, _retired);
        }

        public SecondaryIndex Index { get; }

        // What each insert from Start on did to its leaf.
        public List<SplitKindEnum> Kinds { get; } = [];

        public int Leaves => LeafCounts().Count;

        // How many entries each leaf holds, in the order of the tree.
        public List<int> LeafCounts() => [.. Index.Tree.Nodes().Where(node => node.Level == 0).Select(node => node.Items.Count)];

        // Inserts an entry whose key orders by the number given, of texts as wide as given, and returns it.
        public byte[] Insert(long number, int width)
        {
            var entry = EntryOf(_roots, Index, new RootHandle(1, _identity++), KeyOf(number, width), _random);
            var watch = SplitWatch.Before(Index, entry);

            Assert.True(Index.Tree.TryReserve(inserts: 1, removes: 0));
            Index.Tree.Insert(entry);

            if (_started)
            {
                Kinds.Add(watch.After(Index, entry));
                _published.Inserts++;
            }

            AfterChange();

            return entry;
        }

        public void Remove(byte[] entry)
        {
            Assert.True(Index.Tree.TryReserve(inserts: 0, removes: 1));
            Index.Tree.Remove(entry);
            _published.Removes += _started ? 1 : 0;
            AfterChange();
        }

        // Rewrites the entry with the key given, the same by the order, and returns the entry that replaced it.
        public byte[] Rewrite(byte[] entry, string key)
        {
            var rewritten = EntryOf(_roots, Index, IndexLayout.IdentityOf(entry), key, _random);

            Assert.True(Index.Tree.TryReserve(inserts: 1, removes: 0));
            Index.Tree.Rewrite(rewritten);
            _published.Inserts += _started ? 1 : 0;
            AfterChange();

            return rewritten;
        }

        public void Start()
        {
            _retired.Drain();
            _start = ReservationNeed.NodesOf(Index);
            _before = _item.Arena.Counters;
            _started = true;
        }

        public void Dispose()
        {
            _item.Dispose();
            _roots.Dispose();
        }

        private void AfterChange()
        {
            if (!_started)
            {
                _retired.Drain();

                return;
            }

            var (taken, retired) = TakenSince(_item.Arena, Index.Layout, _before);
            var nodes = ReservationNeed.NodesBound(Index.Layout, _start, _published.Inserts, _published.Removes);
            var places = ReservationNeed.PlacesBound(Index.Layout, _start, _published.Inserts, _published.Removes);
            var changes = $"{Index.Layout.Index.Name}: {_published.Inserts} inserts and {_published.Removes} removes";

            Assert.True(taken <= nodes, $"{changes} took {taken} nodes, above {nodes}.");
            Assert.True(retired <= places, $"{changes} retired {retired} nodes, above {places}.");
        }
    }
}
