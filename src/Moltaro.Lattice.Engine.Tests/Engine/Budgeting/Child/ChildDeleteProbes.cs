using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Child;

// Probes of the reserve for one delete beside a child: a child admits no write and holds no block for one
// delete. The master has a budget of eight segments of 4 MiB and the schema Indexed, four Int64 fields each in
// an index of its own.
public sealed class ChildDeleteProbes
{
    private const long Limit = 8L * Segment;

    private static readonly LatticeSchema Indexed = ManyIndexesSchema.Of("Indexed", 4);

    [Fact]
    public async Task Child_that_applied_indexed_entities_holds_no_block_for_one_delete()
    {
        await using var master = await OpenAsync(Limit, new CountingNativeAllocator(), listen: true, schema: Indexed);
        var indexed = master.Set("Indexed");

        for (var id = 1L; id <= 20; id++)
        {
            await indexed.InsertAsync(ManyIndexesSchema.RecordOf(indexed, id, [id, id, id, id])).AsTask().WaitAsync(Bound);
        }

        var deleted = await indexed.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, Limit),
            new EngineTestInputs { Allocator = new CountingNativeAllocator(), DisableBackgroundMaintenance = true });
        await child.WaitForPositionAsync(deleted.Position, Bound);

        Assert.Equal([(1_024, 8)], master.HeldNodeBlocks());
        Assert.Empty(child.HeldNodeBlocks());
        Assert.Equal(0, child.Counters.Arena.HeldBytes);
    }
}
