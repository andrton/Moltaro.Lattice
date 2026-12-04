using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Text;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Memory.RuntimeLayout;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Constants;

// The array of the slots of the protection of reads depends on the processors of the host alone
// (ReadEpochs.SlotCount), so the headroom holds it as its bytes beside the parts measured on one host,
// and covers it on every host (docs/design/storage-and-maintenance.md, the memory budget). It holds
// nothing else, also for a schema whose texts the text table holds: what a read may keep of the text
// table after a change keeps its charge until the reads have left.
public sealed class ReadSlotHeadroomTests
{
    [Theory]
    [InlineData(nameof(PieceSchema))]
    [InlineData(nameof(TextSchema))]
    public async Task The_headroom_holds_the_bytes_of_the_read_slots_of_the_host_beside_its_measured_parts(string schemaName)
    {
        var schema = schemaName == nameof(TextSchema) ? TextSchema.Utf8 : PieceSchema.Schema;
        await using var node = await OpenAsync(16L * Segment, new CountingNativeAllocator(), schema: schema);

        var types = schema.EntityTypes.Count;
        var indexes = types + schema.EntityTypes.Sum(entityType => entityType.Indexes.Count);
        var parts = Headroom.InstanceBytes + types * Headroom.EntityTypeBytes + indexes * Headroom.IndexBytes;
        var slots = new ReadEpochs(new object()).SlotCount;
        Assert.Equal(parts + ArrayBytes(typeof(EpochSlot), slots), node.InspectHeld().Headroom);
    }
}
