using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Structures;

// Room for arrays released after the reads is made in a store before a structure changes, so that the
// hand-over after the change cannot fail. A change refused after its room was made hands nothing over,
// and the store then holds room alone. A look, and a maintenance step whatever its limit of work, that
// finds the store holding no array lets it go with its charge, so that nothing is charged at rest for
// nothing (docs/design/storage-and-maintenance.md, the memory budget).
//
// The refused change is the growth of the directory of the overflow pages of a primary index: the second
// insert reserved in a new index needs a second page, its directory of one page grows, and room for the
// old directory is made first (OverflowBuckets.AddPage). The budget is left with room for the store alone,
// so the page is refused after it.
public sealed class RoomOnlyStoreTests
{
    private const long Limit = 64L * 1024 * 1024;

    // The places of the smallest store, which the first room makes (MemoryBudget.TryReserveAfterReads).
    private const int SmallestStore = 4;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_store_that_holds_only_the_room_of_a_refused_page_of_overflow_buckets_is_let_go_by_the_next_look_or_maintenance_step(bool step)
    {
        var budget = new MemoryBudget(Limit);
        using var arena = ArenaOf(budget);
        var retired = RetiredOf(arena);
        var index = new PrimaryIndex(retired);

        index.Reserve(Hash(1));
        LeaveRoomForTheStoreAlone(budget);
        Assert.Throws<BudgetRefusedException>(() => index.Reserve(Hash(2)));
        Assert.Equal((0, SmallestStore), budget.AfterReadsRoom);

        if (step)
        {
            Assert.Equal(0, retired.DrainStep(1));
        }
        else
        {
            retired.Drain();
        }

        Assert.Equal((0, 0), budget.AfterReadsRoom);
    }

    // Room for the two arrays of a leaf of the text locator, as a change of the locator makes it before it
    // replaces a leaf a read reached, is more than a maintenance step of one unit of work releases; the
    // step lets the store go all the same, since letting it go is not a unit of the work.
    [Fact]
    public void A_maintenance_step_of_one_unit_lets_go_a_store_that_holds_room_for_two_arrays_and_no_array()
    {
        var budget = new MemoryBudget(Limit);
        using var arena = ArenaOf(budget);
        var retired = RetiredOf(arena);

        budget.ReserveAfterReads(2);
        Assert.Equal((0, SmallestStore), budget.AfterReadsRoom);

        Assert.Equal(0, retired.DrainStep(1));
        Assert.Equal((0, 0), budget.AfterReadsRoom);
    }

    private static Arena ArenaOf(MemoryBudget budget) => new(new ArenaOptions { MemoryLimit = new ArenaOptions().SegmentSize }, budget);

    // The retirement of the arena, which frees into its budget; no read is ever inside.
    private static RetiredMemory RetiredOf(Arena arena) =>
        new(new ReadEpochs(ReadyLifecycle.Of(new object())), arena, new RootTable(new MemoryBudget(), pageLimit: null, countsLifetimes: false));

    // Reserves all of the budget but the bytes of the smallest store.
    private static void LeaveRoomForTheStoreAlone(MemoryBudget budget) =>
        Assert.True(budget.TryReserve(Limit - budget.Charged - MemoryBudget.ArrayBytes<ReplacedArray>(SmallestStore)));

    private static uint Hash(uint key) => key * 2_654_435_761u;
}
