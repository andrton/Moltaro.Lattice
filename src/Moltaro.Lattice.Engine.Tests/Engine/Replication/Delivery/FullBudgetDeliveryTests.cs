using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// The buffers of a connection are charged once, at the turn of its child
// (docs/design/storage-and-maintenance.md, "The memory budget"): delivery collects frames only while the
// next one fits the buffer of the frames to send, and sends what waits before it adds one that does not,
// so a full budget never ends the connection of a live child. The sender of the master is held before it
// drains the reply of a write the child forwarded, a burst is committed meanwhile, and the budget is filled:
// once the sender goes on, the reply, the small transaction of that write and the first frame of a
// transaction larger than a frame are more than one frame of delivery.
public sealed class FullBudgetDeliveryTests
{
    [Fact]
    public async Task A_master_whose_budget_is_full_keeps_a_child_whose_delivery_needs_more_than_one_frame_and_the_child_applies_everything()
    {
        var drainReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            ListenUri = LoopbackAddresses.NextListenUri(),
            MemoryLimit = 64L * Segment,
        }, new EngineTestInputs
        {
            Allocator = new CountingNativeAllocator(),
            DisableBackgroundMaintenance = true,
            BeforeMasterReplyDrain = async closing =>
            {
                drainReached.TrySetResult();
                await releaseDrain.Task.WaitAsync(Bound, closing);
            },
        });
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        var source = master.Set<PieceSchema.Piece>();
        await source.InsertAsync(PieceSchema.Of(1, 8));
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(master.ListenUri!), new EngineTestInputs());
        var local = child.Set<PieceSchema.Piece>();

        var forwarded = local.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
        try
        {
            await drainReached.Task.WaitAsync(Bound);
            await source.InsertAsync(PieceSchema.Of(3, 8)).AsTask().WaitAsync(Bound);
            await source.InsertAsync(PieceSchema.Of(4, 8, data: 200_000)).AsTask().WaitAsync(Bound);
            var burst = await source.InsertAsync(PieceSchema.Of(5, 8)).AsTask().WaitAsync(Bound);

            using (LeaveAbout(master, 0, out _))
            {
                releaseDrain.TrySetResult();

                await forwarded.WaitAsync(Bound);
                await child.WaitForPositionAsync(burst.Position, Bound).AsTask().WaitAsync(Bound);
            }

            Assert.Equal(200_000, local.Get(4L)?.Data?.Length);
            Assert.NotNull(local.Get(5L));

            var after = await local.InsertAsync(PieceSchema.Of(6, 8)).AsTask().WaitAsync(Bound);
            Assert.Equal(master.Position, after.Position);
            Assert.NotNull(local.Get(6L));
        }
        finally
        {
            releaseDrain.TrySetResult();
        }
    }
}
