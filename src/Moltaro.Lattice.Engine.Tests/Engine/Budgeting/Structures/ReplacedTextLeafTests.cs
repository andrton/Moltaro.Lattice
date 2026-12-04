using System.Reflection;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Text;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Text;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Text.TextMetadataTestAccess;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Structures;

// A leaf of the locator of the text table that a change replaces by a copy or drops, and a branch of its
// pages that a change drops, may still be held by a read that walked to it. A branch the root of the pages
// collapses past keeps its first child, so that a read walking the old root still finds its page; such a
// read reaches every branch the collapse dropped, one for each level, and the leaf below them. So each of
// their arrays keeps its charge, reported among the arrays released after the reads, until the reads that
// could hold it have left and a drain has run; then the charge is lower by exactly those arrays, each
// once, and at rest the counter of the text table is the charge of the arrays it holds and the charge is
// the inventory (docs/design/storage-and-maintenance.md, the memory budget). Each case holds a read inside
// the protection of reads while the locator changes; the objects that read took, the root of the pages or
// a leaf, the test holds itself, so that what is held does not depend on the code the JIT makes.
public sealed class ReplacedTextLeafTests
{
    private const long Limit = 64L * Segment;

    // The IDs of the first page of the locator, 1 to 63, which the texts take in order; ID 0 is no text.
    private const int FirstPageTexts = 63;

    // The texts that stay: IDs 1 to 32 of the first page, so that the trim copies its leaf of 64 IDs to one of 32.
    private const int Kept = 32;

    [Theory]
    [InlineData(2_100, 2)]
    [InlineData(70_000, 3)]
    public async Task A_read_that_took_the_old_root_keeps_every_branch_the_collapse_dropped_charged_until_it_leaves(int texts, int levels)
    {
        var allocator = new CountingNativeAllocator();
        await using var node = await OpenAsync(Limit, allocator, schema: TextSchema.Utf8);
        var (reader, root, leaf, atEntry) = await DeleteAllButTheFirstPageUnderAReadAsync(node, texts);
        using (reader)
        {
            Settle(node);

            var whileIn = ExpectKept(node, allocator, atEntry);
            ExpectCollapsed(node, root, levels);
            await reader.ReleaseAsync();
            ExpectReleasedOnce(node, allocator, whileIn);
        }

        GC.KeepAlive(root);
        GC.KeepAlive(leaf);
    }

    [Fact]
    public async Task Pages_the_maintenance_turns_collapse_keep_their_branches_charged_until_the_read_leaves()
    {
        var allocator = new CountingNativeAllocator();
        await using var node = await OpenAsync(Limit, allocator, schema: TextSchema.Utf8);
        var (reader, root, leaf, atEntry) = await DeleteAllButTheFirstPageUnderAReadAsync(node, 2_100);
        using (reader)
        {
            // The turns of the automatic maintenance free the deleted texts and trim the locator, as they run
            // while the read is in; each turn also releases the arrays whose reads have left.
            for (var turn = 0; !UnderWrites(node, parts => LocatorRoot(parts.Arena.Texts) is TextLocator.Leaf { Capacity: Kept }); turn++)
            {
                Assert.True(turn < 10_000, "The maintenance turns did not collapse and trim the locator.");
                Assert.True(node.TryRunMaintenanceTurn());
            }

            var whileIn = ExpectKept(node, allocator, atEntry);
            ExpectCollapsed(node, root, levels: 2);
            await reader.ReleaseAsync();
            ExpectReleasedOnce(node, allocator, whileIn);
        }

        GC.KeepAlive(root);
        GC.KeepAlive(leaf);
    }

    [Fact]
    public async Task Through_a_migration_of_the_bucket_sets_and_the_collapse_of_the_locator_every_array_the_locator_lets_go_waits_for_the_read()
    {
        var allocator = new CountingNativeAllocator();
        await using var node = await OpenAsync(Limit, allocator, schema: TextSchema.Utf8);
        var (reader, root, leaf, atEntry) = await DeleteAllButTheFirstPageUnderAReadAsync(node, 2_100);
        using (reader)
        {
            // The deleted texts leave 32 entries, which need far fewer buckets than the set has: maintenance
            // migrates them to a smaller set, one step at a time, and trims the locator. Each step is checked.
            node.DrainRetired();
            var migrating = 0;
            for (var step = 0; Maintain(node, 1) != 0; step++)
            {
                Assert.True(step < 10_000, "The text table did not settle.");
                var capacity = TextMetadataTestAccess.Capacity(node);
                migrating += capacity.Migrating && capacity.OldBuckets.Count != 0 ? 1 : 0;
                ExpectKept(node, allocator, atEntry, letGo: false);
            }

            Assert.True(migrating > 0, "No step was taken while the old bucket set held pages.");
            var whileIn = ExpectKept(node, allocator, atEntry);
            ExpectCollapsed(node, root, levels: 2);
            await reader.ReleaseAsync();
            ExpectReleasedOnce(node, allocator, whileIn);
        }

        GC.KeepAlive(root);
        GC.KeepAlive(leaf);
    }

    [Fact]
    public async Task A_leaf_copied_for_a_new_text_stays_charged_until_the_read_leaves()
    {
        var allocator = new CountingNativeAllocator();
        await using var node = await OpenAsync(Limit, allocator, schema: TextSchema.Utf8);
        var depots = node.Set<TextSchema.Depot>();

        // Two texts give the first page a leaf with room for two; the third copies it to a leaf with room for four.
        await WriteAsync(node, 1, 2, delete: false);
        node.DrainRetired();
        using var reader = await HeldRead.StartAsync(node, () => depots.Get(1L)?.Id);
        var (leaf, atEntry) = UnderWrites(node, parts => (parts.Arena.Texts.Locator.LeafOf(1)!, LocatorArrays(parts.Arena.Texts)));
        Assert.Equal(2, leaf.Capacity);

        await depots.InsertAsync(CounterDepot(3)).AsTask().WaitAsync(Bound);
        Assert.Equal(4, UnderWrites(node, parts => parts.Arena.Texts.Locator.LeafOf(1)!.Capacity));

        var whileIn = ExpectKept(node, allocator, atEntry);
        await reader.ReleaseAsync();
        ExpectReleasedOnce(node, allocator, whileIn);
        GC.KeepAlive(leaf);
    }

    [Fact]
    public async Task A_leaf_the_maintenance_copies_smaller_stays_charged_until_the_read_leaves()
    {
        var allocator = new CountingNativeAllocator();
        await using var node = await OpenAsync(Limit, allocator, schema: TextSchema.Utf8);
        var depots = node.Set<TextSchema.Depot>();

        // The 63 texts of the first page give it a leaf with room for 64; once all but three are gone, the trim
        // copies it to a leaf with room for four.
        await WriteAsync(node, 1, FirstPageTexts, delete: false);
        await WriteAsync(node, 4, FirstPageTexts, delete: true);
        node.DrainRetired();
        using var reader = await HeldRead.StartAsync(node, () => depots.Get(1L)?.Id);
        var (leaf, atEntry) = UnderWrites(node, parts => (parts.Arena.Texts.Locator.LeafOf(1)!, LocatorArrays(parts.Arena.Texts)));
        Assert.Equal(64, leaf.Capacity);

        Settle(node);
        Assert.Equal(4, UnderWrites(node, parts => parts.Arena.Texts.Locator.LeafOf(1)!.Capacity));

        var whileIn = ExpectKept(node, allocator, atEntry);
        await reader.ReleaseAsync();
        ExpectReleasedOnce(node, allocator, whileIn);
        GC.KeepAlive(leaf);
    }

    // Inserts the texts, then, while a read keeps the deletes retired, deletes all but the first 32. Then a
    // second read enters, and the test takes what it would walk: the root of the pages of the locator and the
    // leaf of the first page, with the arrays of the locator at that moment. The first read leaves, so that
    // the deleted texts can be freed while the second is in.
    private static async Task<(HeldRead Reader, object Root, TextLocator.Leaf Leaf, List<HeldArray> AtEntry)>
        DeleteAllButTheFirstPageUnderAReadAsync(EngineDatabase node, int texts)
    {
        var depots = node.Set<TextSchema.Depot>();
        await WriteAsync(node, 1, texts, delete: false);
        Settle(node);

        HeldRead? reader = null;
        using var keeper = await HeldRead.StartAsync(node, () => depots.Get(1L)?.Id);
        try
        {
            await WriteAsync(node, Kept + 1, texts, delete: true);

            // The drain frees nothing while the first read is in, but moves the epoch on, so that the second
            // read enters after the deletes and does not keep them retired.
            node.DrainRetired();
            reader = await HeldRead.StartAsync(node, () => depots.Get(2L)?.Id);
            var (root, leaf, atEntry) = UnderWrites(node, parts =>
                (LocatorRoot(parts.Arena.Texts)!, parts.Arena.Texts.Locator.LeafOf(1)!, LocatorArrays(parts.Arena.Texts)));
            Assert.IsType<TextPages<TextLocator.Leaf>.Branch>(root);
            Assert.Equal(64, leaf.Capacity);
            await keeper.ReleaseAsync();
            return (reader, root, leaf, atEntry);
        }
        catch
        {
            reader?.Dispose();
            throw;
        }
    }

    // While the read is in: the counter is the arrays of the table, the charge is the inventory with the
    // headroom, and every array the locator held when the read entered and holds no longer is charged among
    // the arrays released after the reads. With letGo, the locator has let some array go by now.
    private static HeldMemory ExpectKept(EngineDatabase node, CountingNativeAllocator allocator, List<HeldArray> atEntry, bool letGo = true)
    {
        ExpectAccounting(node);
        var held = ExpectAtRest(node, allocator);
        var now = UnderWrites(node, parts => LocatorArrays(parts.Arena.Texts));
        var gone = Added(Shapes(atEntry), Shapes(now));
        Assert.True(!letGo || gone.Count != 0, "The locator let no array go while the read was in.");
        var notWaiting = Added(gone, Shapes(Waiting(held)));
        Assert.True(notWaiting.Count == 0,
            $"{notWaiting.Count} of the {gone.Count} arrays the locator let go while the read was in are not charged: {Describe(notWaiting)}.");
        return held;
    }

    // After the read has left and a drain has run: nothing waits for the reads, the charge is lower than while
    // the read was in by exactly the arrays that waited, and the counter and the balance at rest hold.
    private static void ExpectReleasedOnce(EngineDatabase node, CountingNativeAllocator allocator, HeldMemory whileIn)
    {
        node.DrainRetired();
        ExpectAccounting(node);
        var after = ExpectAtRest(node, allocator);
        Assert.Empty(Waiting(after));
        Assert.Equal(whileIn.Charged - Waiting(whileIn).Sum(ArrayBytes), after.Charged);
    }

    // The premise of a case that collapses the pages: the locator holds the leaf of the first page alone, and
    // the old root the read took reaches the branches the collapse dropped, one for each level.
    private static void ExpectCollapsed(EngineDatabase node, object root, int levels)
    {
        var live = UnderWrites(node, parts => Reachable(LocatorRoot(parts.Arena.Texts)));
        Assert.IsType<TextLocator.Leaf>(Assert.Single(live));
        var dropped = Reachable(root).Count(item => item is TextPages<TextLocator.Leaf>.Branch && !live.Contains(item));
        Assert.Equal(levels, dropped);
    }

    // The arrays the locator holds, its branches and its leaves, as it reports them.
    private static List<HeldArray> LocatorArrays(TextTable texts)
    {
        var capacity = TextCapacity.Of(texts);
        return [.. capacity.LocatorDirectory, .. capacity.LocatorLeaves];
    }

    // The arrays that wait for the reads to be released, without the store that keeps them.
    private static List<HeldArray> Waiting(HeldMemory held) =>
        [.. held.Arrays.Where(array => array.Owner == "RetiredMemory" && array.ElementType != typeof(ReplacedArray))];

    // The arrays by their element type and length alone, whatever structure reports them.
    private static List<HeldArray> Shapes(IEnumerable<HeldArray> arrays) => [.. arrays.Select(array => array with { Owner = "" })];

    private static string Describe(IEnumerable<HeldArray> arrays) =>
        string.Join(", ", arrays.GroupBy(array => (array.ElementType.Name, array.Length)).Select(group => $"{group.Key.Name}[{group.Key.Length}] x{group.Count()}"));

    // The root of the pages of the locator, which a read takes first (TextPages.Get). It has no surface of its
    // own, so it is read from its fields, under the lock of the writes.
    private static object? LocatorRoot(TextTable texts)
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var pages = typeof(TextLocator).GetField("_pages", Fields)!.GetValue(texts.Locator)!;
        return pages.GetType().GetField("_root", Fields)!.GetValue(pages);
    }

    // Every branch and leaf a walk from the root reaches.
    private static HashSet<object> Reachable(object? root)
    {
        var found = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<object>();
        if (root is not null)
        {
            pending.Push(root);
        }

        while (pending.Count != 0)
        {
            var item = pending.Pop();
            if (found.Add(item) && item is TextPages<TextLocator.Leaf>.Branch branch)
            {
                foreach (var child in branch.Children.OfType<object>())
                {
                    pending.Push(child);
                }
            }
        }

        return found;
    }

    // Frees what was retired, then lets the maintenance of the text table run until it has nothing left to do.
    private static void Settle(EngineDatabase node)
    {
        node.DrainRetired();
        for (var turn = 0; Maintain(node, 64) != 0; turn++)
        {
            Assert.True(turn < 10_000, "The text table did not settle.");
        }
    }

    // Inserts the depots with the keys from first to last, each with a text of its own, or deletes them, as one batch.
    private static Task WriteAsync(EngineDatabase node, int first, int last, bool delete)
    {
        var batch = node.CreateWriteBatch();
        for (var key = first; key <= last; key++)
        {
            if (delete)
            {
                batch.Delete<TextSchema.Depot>(key);
            }
            else
            {
                batch.Insert(CounterDepot(key));
            }
        }

        return batch.CommitAsync().AsTask().WaitAsync(Bound);
    }

    private static TextSchema.Depot CounterDepot(int key) => new() { Id = key, Area = $"area-{key:D6}" };
}
