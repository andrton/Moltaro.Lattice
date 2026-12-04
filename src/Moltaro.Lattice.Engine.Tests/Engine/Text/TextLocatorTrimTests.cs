using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Text;
using static Moltaro.Lattice.Engine.Tests.Engine.Text.TextMetadataTestAccess;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Text;

// A leaf of the locator of the text table grows by a copy twice as large when its IDs outgrow it, and the
// bounded maintenance trims it by a copy only once its IDs fall to a quarter of it or below, to the
// smallest capacity they fill at most half of: at a quarter that is half the capacity, as a dynamic table
// contracts (Cormen et al., Introduction to Algorithms, section 17.4). Between the two a leaf is neither
// grown nor trimmed, so IDs taken and given back around a power of two do not copy it back and forth. A
// leaf whose IDs are all given back is dropped by the maintenance, and a copy a trim makes hands over the
// leaf it replaces as every other copy does: when a text of it was published, its arrays wait for the reads
// in progress (docs/design/storage-and-maintenance.md, the memory budget).
//
// The cases work on the second page of the locator, IDs 64 to 127, which the texts take in order once the
// first is full; the first page has no ID 0, which is no text, and its leaf is shaped by that.
public sealed class TextLocatorTrimTests
{
    internal const string TrimmedAtTheNextPowerOfTwo = "A leaf is still trimmed as soon as its IDs fit a smaller power of two, not once they fall to a quarter of it.";

    // The IDs of the first page, 1 to 63, which the depots with the keys 1 to 63 take.
    private const int FirstPageTexts = 63;

    // The key of the depot whose text takes ID 64, the first of the second page; the depots after it take
    // the IDs after it, in the order of their keys.
    private const int SecondPage = 1_000;

    private const uint FirstIdOfSecondPage = 64;

    // The capacity of a leaf of 33 IDs, and the IDs it keeps between the deletes and the inserts.
    private const int AroundHalf = 33;

    private const int Rounds = 4;

    [Fact(Skip = TrimmedAtTheNextPowerOfTwo)]
    public async Task Deletes_and_inserts_around_half_of_a_leaf_keep_the_same_leaf_instead_of_copying_it_back_and_forth()
    {
        await using var node = await OpenAsync();
        await WriteAsync(node, SecondPage, SecondPage + AroundHalf - 1, delete: false);
        var leaf = SecondPageLeaf(node);
        Assert.Equal(64, leaf.Capacity);

        // Each round gives back the last ID, so that the leaf holds 32, then takes it again for a new text.
        var last = SecondPage + AroundHalf - 1;
        for (var round = 1; round <= Rounds; round++)
        {
            await WriteAsync(node, last, last, delete: true);
            Settle(node);
            Assert.Same(leaf, SecondPageLeaf(node));

            last = SecondPage + (round * 100);
            await WriteAsync(node, last, last, delete: false);
            Settle(node);
            Assert.Same(leaf, SecondPageLeaf(node));
        }
    }

    [Theory(Skip = TrimmedAtTheNextPowerOfTwo)]
    [InlineData(64, 16)]
    [InlineData(32, 8)]
    [InlineData(16, 4)]
    [InlineData(8, 2)]
    [InlineData(4, 1)]
    public async Task A_leaf_whose_IDs_fall_to_a_quarter_of_it_is_trimmed_to_half_its_capacity(int capacity, int kept)
    {
        await using var node = await OpenAsync();
        await LeaveAsync(node, capacity, kept);

        Assert.Equal(capacity / 2, SecondPageLeaf(node).Capacity);
    }

    [Theory(Skip = TrimmedAtTheNextPowerOfTwo)]
    [InlineData(64, 17)]
    [InlineData(64, 32)]
    [InlineData(32, 9)]
    [InlineData(16, 5)]
    [InlineData(8, 3)]
    [InlineData(4, 2)]
    public async Task A_leaf_whose_IDs_stay_above_a_quarter_of_it_is_not_trimmed(int capacity, int kept)
    {
        await using var node = await OpenAsync();
        await WriteAsync(node, SecondPage, SecondPage + capacity - 1, delete: false);
        var leaf = SecondPageLeaf(node);
        Assert.Equal(capacity, leaf.Capacity);

        await WriteAsync(node, SecondPage + kept, SecondPage + capacity - 1, delete: true);
        Settle(node);

        Assert.Same(leaf, SecondPageLeaf(node));
    }

    // Deletes that the maintenance trims after all of them took effect leave the leaf where trims of half,
    // one at each delete that brings its IDs to a quarter, would have left it.
    [Theory(Skip = TrimmedAtTheNextPowerOfTwo)]
    [InlineData(64, 3, 8)]
    [InlineData(64, 1, 2)]
    [InlineData(32, 2, 4)]
    public async Task A_leaf_whose_IDs_fall_below_a_quarter_of_it_is_trimmed_to_the_smallest_capacity_they_fill_at_most_half_of(int capacity, int kept, int trimmed)
    {
        await using var node = await OpenAsync();
        await LeaveAsync(node, capacity, kept);

        Assert.Equal(trimmed, SecondPageLeaf(node).Capacity);
    }

    [Fact]
    public async Task A_leaf_whose_IDs_are_all_given_back_is_still_dropped_by_the_maintenance()
    {
        await using var node = await OpenAsync();
        await WriteAsync(node, SecondPage, SecondPage + 7, delete: false);
        Assert.Equal(4, TextMetadataTestAccess.Capacity(node).LocatorLeaves.Count);

        await WriteAsync(node, SecondPage, SecondPage + 7, delete: true);
        node.DrainRetired();
        Assert.Equal(4, TextMetadataTestAccess.Capacity(node).LocatorLeaves.Count);

        Settle(node);
        Assert.Equal(2, TextMetadataTestAccess.Capacity(node).LocatorLeaves.Count);
    }

    [Fact]
    public async Task A_leaf_a_trim_replaces_after_a_text_of_it_was_published_waits_for_the_reads_in_progress()
    {
        await using var node = await OpenAsync();
        await WriteAsync(node, SecondPage, SecondPage + 63, delete: false);
        await WriteAsync(node, SecondPage + 16, SecondPage + 63, delete: true);
        node.DrainRetired();

        using (var reader = await HeldRead.StartAsync(node, () => node.Set<TextSchema.Depot>().Get(1L)?.Id))
        {
            Settle(node);
            Assert.True(SecondPageLeaf(node).Capacity < 64);
            Assert.Equal(new[] { typeof(int), typeof(long) }, WaitingOfSixtyFour(node));

            await reader.ReleaseAsync();
        }

        node.DrainRetired();
        Assert.Empty(WaitingOfSixtyFour(node));
    }

    // An instance whose first page of text IDs is full, so that the next texts take the second.
    private static async Task<EngineDatabase> OpenAsync()
    {
        var node = await EngineMaster.OpenAsync(TextSchema.Utf8, new EngineTestInputs { DisableBackgroundMaintenance = true });
        try
        {
            await WriteAsync(node, 1, FirstPageTexts, delete: false);
            return node;
        }
        catch
        {
            await node.DisposeAsync();
            throw;
        }
    }

    // A leaf of the capacity on the second page, of which the first IDs, as many as kept, stay; the others
    // are given back, and the maintenance has done all it would.
    private static async Task LeaveAsync(EngineDatabase node, int capacity, int kept)
    {
        await WriteAsync(node, SecondPage, SecondPage + capacity - 1, delete: false);
        Assert.Equal(capacity, SecondPageLeaf(node).Capacity);

        await WriteAsync(node, SecondPage + kept, SecondPage + capacity - 1, delete: true);
        Settle(node);
    }

    private static TextLocator.Leaf SecondPageLeaf(EngineDatabase node) =>
        UnderWrites(node, parts => parts.Arena.Texts.Locator.LeafOf(FirstIdOfSecondPage)!);

    // The element types of the arrays of 64 places that wait for the reads, in order: those of a leaf of 64
    // IDs, which no other structure of these cases holds.
    private static Type[] WaitingOfSixtyFour(EngineDatabase node) =>
        [.. node.InspectHeld().Arrays
            .Where(array => array.Owner == "RetiredMemory" && array.ElementType != typeof(ReplacedArray) && array.Length == 64)
            .Select(array => array.ElementType)
            .OrderBy(type => type.Name)];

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
                batch.Insert(new TextSchema.Depot { Id = key, Area = $"area-{key:D6}" });
            }
        }

        return batch.CommitAsync().AsTask().WaitAsync(Bound);
    }
}
