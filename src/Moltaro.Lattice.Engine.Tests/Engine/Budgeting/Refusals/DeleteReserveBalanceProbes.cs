using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// Probes of the reserve for one delete against its bytes (docs/design/storage-and-maintenance.md, "The reserve
// for one delete" and "The balance"): the charge reads above the limit only while a single delete has the
// reserve, by the bytes of the reserve at most, and the reserve is whole again once the delete has completed
// and what it retired is released.
// Each test opens a budget of three segments of 4 MiB and holds a charged array that leaves at most 7 bytes
// free, so that every write is refused by ordinary admission and only the reserve can pay for a delete.
public sealed class DeleteReserveBalanceProbes
{
    private const long Limit = 3L * Segment;

    // Indexed: the key Id and four Int64 fields, each in a secondary index of its own.
    private static readonly LatticeSchema Indexed = ManyIndexesSchema.Of("Indexed", 4);

    // The delete needs 1 + 4 x 2 places in the queue of what is retired, which holds 4 after one insert, so the
    // queue grows twice on the bytes the reserve lends. Once the drain has emptied it, its ring goes back to the
    // places it had before the delete.
    [Fact]
    public async Task Charge_at_rest_after_a_delete_that_grew_the_queue_of_what_is_retired_on_the_reserve_is_within_the_limit()
    {
        var allocator = new CountingNativeAllocator();
        await using var database = await OpenAsync(Limit, allocator, schema: Indexed);
        var indexed = database.Set("Indexed");
        await indexed.InsertAsync(ManyIndexesSchema.RecordOf(indexed, 1L, [1, 1, 1, 1])).AsTask().WaitAsync(Bound);
        database.DrainRetired();
        var places = RetiredPlaces(database);
        using var holder = LeaveAbout(database, 0, out var left);

        Assert.True((await indexed.DeleteAsync(1L).AsTask().WaitAsync(Bound)).Changed);
        database.DrainRetired();

        var held = database.InspectHeld();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Free before the delete: {left} B; places of the queue {places} -> {RetiredPlaces(database)}; charge at rest {held.Charged - Limit:+#;-#;0} B against the limit.");

        Assert.Equal(HeldInventory.Inventory(held) + held.Headroom, held.Charged);
        Assert.True(held.Charged <= Limit, $"At rest after the delete the charge is {held.Charged - Limit} B above the limit.");
        OwnershipAudit.Expect(database);
    }

    // The places of the ring of the queue of what is retired, as the queue reports its array.
    private static int RetiredPlaces(EngineDatabase database) =>
        database.InspectHeld().Arrays.Where(array => array.Owner == "RetiredQueue").Select(array => array.Length).DefaultIfEmpty(0).Max();
}
