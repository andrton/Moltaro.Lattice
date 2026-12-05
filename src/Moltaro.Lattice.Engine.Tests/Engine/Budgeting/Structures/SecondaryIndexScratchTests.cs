using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Structures;

// A secondary index keeps two arrays of its widest entry for the writes: the entry a step of a write builds
// (SecondaryIndex) and the separator of a split (OrderedTree). Their length follows the schema, up to the
// widest entry a node can hold, so no constant of the headroom covers them: they are charged when the index
// opens and reported for as long as the database is open (docs/design/storage-and-maintenance.md, "The
// memory budget").
public sealed class SecondaryIndexScratchTests
{
    [Fact]
    public async Task Each_secondary_index_charges_and_reports_two_arrays_of_its_widest_entry_from_the_open()
    {
        var allocator = new CountingNativeAllocator();
        await using var node = await OpenAsync(64L * Segment, allocator, schema: IndexSchema.Utf8);
        var widest = await MaintenanceStep.RunAfterAdmissionAsync(node, parts =>
            parts.Tables.InSchemaOrder.SelectMany(table => table.Indexes.ToArray()).Select(index => index.Layout.WidestEntryBytes).Order().ToArray());

        var held = ExpectAtRest(node, allocator);

        Assert.Equal(5, widest.Length);
        Assert.Equal(widest, ScratchOf(held, "SecondaryIndex"));
        Assert.Equal(widest, ScratchOf(held, "OrderedTree"));
    }

    // The lengths of the arrays of bytes the owner given reports, in order; an array of another type fails.
    private static int[] ScratchOf(HeldMemory held, string owner)
    {
        var arrays = held.Arrays.Where(array => array.Owner == owner).ToArray();
        Assert.All(arrays, array => Assert.Equal(typeof(byte), array.ElementType));

        return [.. arrays.Select(array => array.Length).Order()];
    }
}
