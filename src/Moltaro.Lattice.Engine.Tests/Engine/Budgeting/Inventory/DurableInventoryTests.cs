using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Inventory;

// A durable master reports all it charges, as a master in memory does (HeldInventory.ExpectAtRest): on a test
// provider with a limit of four segments, before any write, after writes and after a checkpoint.
public sealed class DurableInventoryTests
{
    [Fact]
    public async Task An_open_durable_master_is_at_rest_before_any_write_after_writes_and_after_a_checkpoint()
    {
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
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

    // Deletes past the page of deleted IDs while the budget gives no other page are read back by a checkpoint
    // (docs/design/checkpoint-and-load.md, "Checkpoint"); before it, after one that fails at the read and after one
    // that succeeds, the charge is the inventory.
    [Fact]
    public async Task Unlisted_deletes_and_the_checkpoints_that_read_them_leave_the_budget_at_rest()
    {
        const int Stored = 1100;
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        await using var master = await DurableMaster.OpenWithFourSegmentsAsync(provider, PieceSchema.Schema, allocator);
        var pieces = master.Set<PieceSchema.Piece>();
        using (var batch = master.CreateWriteBatch())
        {
            for (var key = 1L; key <= Stored; key++)
            {
                batch.Insert(PieceSchema.Of(key, 10));
            }

            await batch.CommitAsync().AsTask().WaitAsync(Bound);
        }

        await master.CheckpointAsync().WaitAsync(Bound);
        using (var batch = master.CreateWriteBatch())
        {
            for (var key = 1L; key <= 1024; key++)
            {
                batch.Delete("Piece", key);
            }

            await batch.CommitAsync().AsTask().WaitAsync(Bound);
        }

        using (LeaveAbout(master, 6 * 1024, out _))
        {
            for (var key = 1025L; key <= 1030; key++)
            {
                Assert.True((await pieces.DeleteAsync(key).AsTask().WaitAsync(Bound)).Changed);
            }
        }

        Assert.NotNull(master.UnlistedSince);
        master.DrainRetired();
        ExpectAtRest(master, allocator);

        provider.Reading = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the read.");
        await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync().WaitAsync(Bound));
        provider.Reading = null;
        Assert.NotNull(master.UnlistedSince);
        ExpectAtRest(master, allocator);

        await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Null(master.UnlistedSince);
        Assert.Equal(Stored - 1030, provider.Base.Count);
        master.DrainRetired();
        ExpectAtRest(master, allocator);
    }
}
