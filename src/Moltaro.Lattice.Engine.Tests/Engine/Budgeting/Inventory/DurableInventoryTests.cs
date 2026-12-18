using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Inventory;

// A durable master reports all it charges, as a master in memory does (HeldInventory.ExpectAtRest): on a test
// provider with a limit of four segments, before any write, after writes and after a checkpoint.
public sealed class DurableInventoryTests
{
    [Fact(Skip = ReviewFixes.NotImplemented)]
    public async Task An_open_durable_master_is_at_rest_before_any_write_after_writes_and_after_a_checkpoint()
    {
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
            MemoryLimit = 4L * Segment,
        }, new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true });
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        ExpectAtRest(master, allocator);

        var pieces = master.Set<PieceSchema.Piece>();
        for (var id = 1; id <= 3; id++)
        {
            await pieces.InsertAsync(PieceSchema.Of(id, 4));
        }

        await pieces.DeleteAsync(2L);
        ExpectAtRest(master, allocator);

        await master.CheckpointAsync();
        ExpectAtRest(master, allocator);
    }
}
