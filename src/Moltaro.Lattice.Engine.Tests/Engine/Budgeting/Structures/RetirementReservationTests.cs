using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;
using static Moltaro.Lattice.Engine.Tests.Engine.Protection.RetiredQueueItems;
using static Moltaro.Lattice.TestSupport.Memory.RuntimeLayout;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Structures;

// Both rings make room before publication. Exercise their owners with small rings and the arithmetic
// alone where even a correct growth would need gigabytes (docs/design/storage-and-maintenance.md).
public sealed class RetirementReservationTests
{
    private const string Pending = "Retirement reservations do not yet handle the array limit.";

    private const int TwoToThirty = 1 << 30;

    [Fact(Skip = Pending)]
    public void The_queue_can_grow_directly_to_a_request_while_the_after_reads_store_keeps_doubling()
    {
        Check(0, 3, 4, 4);
        Check(0, 4, 4, 4);
        Check(0, 5, 5, 8);
        Check(4, 7, 8, 8);
        Check(4, 8, 8, 8);
        Check(4, 9, 9, 16);
        Check(4, TwoToThirty - 1, TwoToThirty - 1, TwoToThirty);
        Check(4, TwoToThirty, TwoToThirty, TwoToThirty);
        Check(4, TwoToThirty + 1, TwoToThirty + 1, Array.MaxLength);
        var half = Array.MaxLength / 2;
        Assert.Equal(2 * half, RetiredQueue<RetiredItem>.GrowthCapacity(half, half + 1));
        Assert.Equal(Array.MaxLength, RetiredQueue<RetiredItem>.GrowthCapacity(half + 1, half + 2));
        Check(TwoToThirty, TwoToThirty + 1, Array.MaxLength, Array.MaxLength);
        Check(TwoToThirty, Array.MaxLength - 1, Array.MaxLength, Array.MaxLength);
        Check(TwoToThirty, Array.MaxLength, Array.MaxLength, Array.MaxLength);
        Check(TwoToThirty, Array.MaxLength + 1L, 0, 0);
        Check(4, int.MaxValue, 0, 0);
        Check(4, int.MaxValue + 1L, 0, 0);
        Check(Array.MaxLength, Array.MaxLength + (long)int.MaxValue, 0, 0);

        static void Check(int capacity, long needed, int queue, int store)
        {
            Assert.Equal(queue, RetiredQueue<RetiredItem>.GrowthCapacity(capacity, needed));
            Assert.Equal(store, MemoryBudget.AfterReadsCapacity(capacity, needed));
        }
    }

    [Fact(Skip = Pending)]
    public void A_ring_offset_wraps_even_when_the_sum_exceeds_the_largest_signed_index()
    {
        var last = Array.MaxLength - 1;
        Assert.Equal(last, RetiredQueue<RetiredItem>.RingIndex(last, 0, Array.MaxLength));
        Assert.Equal(0, RetiredQueue<RetiredItem>.RingIndex(last, 1, Array.MaxLength));
        Assert.Equal(last - 1, RetiredQueue<RetiredItem>.RingIndex(last, last, Array.MaxLength));
    }

    [Fact(Skip = Pending)]
    public void The_growth_estimate_covers_both_rings_until_the_old_one_is_released()
    {
        Check(3, 0, 4);
        Check(4, 0, 4);
        Check(5, 4, 8);
        Check(9, 8, 16);
        var half = Array.MaxLength / 2;
        Check(half + 1, half, 2 * half);
        Check(half + 2, half + 1, Array.MaxLength);
        Check(TwoToThirty - 1, TwoToThirty - 2, Array.MaxLength);
        Check(TwoToThirty, TwoToThirty - 1, Array.MaxLength);
        Check(TwoToThirty + 1, TwoToThirty, Array.MaxLength);
        Check(Array.MaxLength - 1, Array.MaxLength - 2, Array.MaxLength);
        Check(Array.MaxLength, Array.MaxLength - 1, Array.MaxLength);

        static void Check(int count, int oldLength, int newLength)
        {
            var previous = oldLength == 0 ? 0 : RingBytes(oldLength);
            Assert.Equal(previous + RingBytes(newLength), RetiredQueue<RetiredItem>.MostGrowthBytes(count));
        }
    }

    [Fact(Skip = Pending)]
    public void A_delete_counts_every_index_before_bounding_the_estimate_by_the_largest_ring()
    {
        Assert.Equal(3_544, Headroom.DeleteReserveBytes(0));
        Assert.Equal(32_320, Headroom.DeleteReserveBytes(3));

        // One root and at most one place per level plus one per secondary index.
        const int perIndex = DeleteReserve.Levels + 1;
        var last = (Array.MaxLength - 1) / perIndex;
        var full = HeldInventory.UnitEstimate(1) + RingBytes(Array.MaxLength);
        Assert.Equal(full + RingBytes(last * perIndex), Headroom.DeleteReserveBytes(last));
        Assert.Equal(full + RingBytes(Array.MaxLength - 1), Headroom.DeleteReserveBytes(last + 1));
        Assert.Equal(full + RingBytes(Array.MaxLength - 1), Headroom.DeleteReserveBytes(int.MaxValue));
    }

    [Fact(Skip = Pending)]
    public void Refusing_more_places_preserves_retired_tables_and_unpublished_reservations_without_a_loan()
    {
        var budget = new MemoryBudget(InstanceBudget.Segment);
        using var arena = new Arena(new ArenaOptions { MemoryLimit = InstanceBudget.Segment }, budget);
        var epochs = new ReadEpochs(ReadyLifecycle.Of(new object()));
        var retired = new RetiredMemory(epochs, arena, new RootTable(budget, pageLimit: null));
        budget.ReserveHeadroom(RingBytes(8), RingBytes(8));
        var baseline = budget.Charged;
        retired.Reserve(4);
        retired.RetireTable(new object(), 16);
        epochs.Advance();
        retired.RetireTable(new object(), 32);
        var tables = ItemsOf(retired.Items);
        budget.Open(budget.Charged);
        budget.ResetPeak();

        Refused(1);
        budget.OpenReserve();
        Refused(int.MaxValue - 3);
        Refused(Array.MaxLength - 3);
        Refused(5);
        Assert.True(budget.IsReserveOpen);
        budget.CloseReserve();

        // A failed loan must not make the drain undo a later growth paid for within the limit.
        budget.Open(budget.Charged + RingBytes(8));
        retired.Reserve();
        Assert.Equal(3, retired.ReservedPlaces);
        Assert.Equal(tables, ItemsOf(retired.Items));
        retired.Release(2);
        retired.RetireTable(new object(), 64);
        Assert.Equal(3, retired.DrainStep(4));
        Assert.Equal(0, retired.IndexBytes);
        Assert.Equal(0, retired.ReservedPlaces);
        Assert.Equal(8, retired.Items.Capacity);
        Assert.Equal(baseline + RingBytes(8), budget.Charged);
        retired.Items.TrimWhenEmpty(budget);
        Assert.Equal(baseline, budget.Charged);

        void Refused(int places)
        {
            var refusal = Assert.Throws<BudgetRefusedException>(() => retired.Reserve(places));
            Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
            Assert.Equal(2, retired.ReservedPlaces);
            Assert.Equal(4, retired.Items.Capacity);
            Assert.Equal(tables, ItemsOf(retired.Items));
            Assert.Equal(48, retired.IndexBytes);
            Assert.Equal(baseline + RingBytes(4), budget.Charged);
            Assert.Equal(budget.Charged, budget.Peak);
        }
    }

    [Fact]
    public void A_growth_paid_for_by_the_delete_reserve_returns_to_its_original_size_when_empty()
    {
        var queue = new RetiredQueue<RetiredItem>();
        var budget = new MemoryBudget();
        budget.ReserveHeadroom(RingBytes(8), RingBytes(8));
        queue.EnsureRoom(4, budget);
        budget.Open(budget.Charged);
        budget.OpenReserve();
        queue.EnsureRoom(5, budget);
        budget.CloseReserve();

        Assert.Equal(8, queue.Capacity);
        Assert.Equal(budget.Limit + RingBytes(8), budget.Peak);
        queue.ReturnLentGrowth(budget);
        Assert.Equal(4, queue.Capacity);
        Assert.Equal(budget.Limit, budget.Charged);
    }

    [Fact(Skip = Pending)]
    public void An_impossible_after_reads_request_keeps_the_wrapped_arrays_and_their_tags_for_reuse()
    {
        var budget = new MemoryBudget(4096);
        var growth = ArrayBytes(typeof(ReplacedArray), 8);
        budget.ReserveHeadroom(growth, growth);
        budget.ReserveAfterReads(4);
        for (var length = 1; length <= 4; length++)
        {
            budget.ReleaseAfterReads(budget.Allocate<long>(length));
            budget.TagAfterReads(length);
        }

        Assert.Equal(2, budget.ReleaseAfterReadsUpTo(2, 4));
        Assert.True(budget.TryReserveAfterReadsWithinLimit(2));
        budget.ReleaseAfterReads(budget.Allocate<long>(5));
        budget.ReleaseAfterReads(budget.Allocate<long>(6));
        budget.Open(budget.Charged);
        budget.ResetPeak();
        budget.OpenReserve();

        const int request = int.MaxValue - 3;
        Assert.False(budget.TryReserveAfterReads(request));
        Assert.False(budget.TryReserveAfterReadsWithinLimit(request));
        var refusal = Assert.Throws<BudgetRefusedException>(() => budget.ReserveAfterReads(request));
        Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
        Assert.True(budget.IsReserveOpen);
        Assert.Equal((4, 4), budget.AfterReadsRoom);
        Assert.Equal(budget.Limit, budget.Charged);
        Assert.Equal(budget.Limit, budget.Peak);

        var held = new List<HeldArray>();
        budget.ReportAfterReads(held, nameof(MemoryBudget));
        Assert.Equal(new[] { 3, 4, 5, 6 }, held.Where(array => array.ElementType == typeof(long)).Select(array => array.Length));
        Assert.True(budget.TryReserveAfterReads(1));
        budget.CloseReserve();
        Assert.Equal((4, 8), budget.AfterReadsRoom);
        Assert.Equal(1, budget.ReleaseAfterReadsUpTo(3, 4));
        Assert.Equal(1, budget.ReleaseAfterReadsUpTo(4, 4));
        var untagged = ArrayBytes(typeof(long), 5) + ArrayBytes(typeof(long), 6);
        Assert.Equal((2, untagged), budget.TagAfterReads(7));
        Assert.Equal(0, budget.ReleaseAfterReadsUpTo(6, 4));
        Assert.Equal(2, budget.ReleaseAfterReadsUpTo(7, 4));
        Assert.Equal((0, 0), budget.AfterReadsRoom);
        Assert.Equal(budget.Headroom, budget.Charged);
    }

    [Fact]
    public void Only_the_lending_after_reads_reservation_can_grow_beyond_the_limit_for_one_delete()
    {
        var budget = new MemoryBudget();
        var growth = ArrayBytes(typeof(ReplacedArray), 16);
        budget.ReserveHeadroom(growth, growth);
        Assert.True(budget.TryReserveAfterReadsWithinLimit(4));
        budget.Open(budget.Charged);
        Assert.False(budget.TryReserveAfterReads(9));
        budget.OpenReserve();
        Assert.False(budget.TryReserveAfterReadsWithinLimit(9));
        Assert.False(budget.TryReserveAfterReads(17));
        Assert.Equal((0, 4), budget.AfterReadsRoom);
        Assert.Equal(budget.Limit, budget.Peak);
        Assert.True(budget.TryReserveAfterReads(9));
        budget.CloseReserve();
        Assert.Equal((0, 16), budget.AfterReadsRoom);
        Assert.Equal(budget.Limit + growth, budget.Peak);
        budget.LetGoAfterReadsStore();
        Assert.Equal(budget.Headroom, budget.Charged);
    }

    private static long RingBytes(int length) => ArrayBytes(typeof(RetiredItem), length);
}
