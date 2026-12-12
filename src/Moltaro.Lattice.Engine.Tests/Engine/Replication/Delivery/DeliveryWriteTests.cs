using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

public sealed class DeliveryWriteTests
{
    [Theory(Skip = ReplicationNodes.DeliveryPending)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_reply_decides_whether_a_forwarded_write_is_known_to_have_committed_at_eviction(bool replied)
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence(holding: false);
        await using var master = await DeliveryMaster.OpenAsync(timeout: TimeSpan.FromSeconds(4),
            inputs: new EngineTestInputs { DeliveryTime = time, Persistence = storage });
        await using var link = FrameRelay.Start(master.ListenUri!, frame => frame.Kind == FrameKindEnum.Transaction ? [] : [frame]);
        var waitingForApplication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            PositionWaitTime = new ControlledTime(afterFirstTimer: waitingForApplication.SetResult),
        });

        try
        {
            // With a reply, the forwarded write itself is the missing change. Without one,
            // hold its persistence while the older unconfirmed change reaches its deadline.
            if (!replied)
            {
                await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
                storage.Hold();
            }

            var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            if (replied)
            {
                await waitingForApplication.Task.WaitAsync(Bound);
            }
            else
            {
                await storage.NextAsync();
            }

            Assert.False(writing.IsCompleted);
            Assert.True(master.Counters.PendingDeliveryBytes > 0);
            time.Advance(TimeSpan.FromSeconds(4));
            time.DeliverDueTimers();
            var loss = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.DoesNotContain(link.FromMaster, frame => frame.Kind == FrameKindEnum.Closed);
            if (replied)
            {
                Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, loss.Error);
                Assert.Equal(master.Position, loss.CommittedPosition);
            }
            else
            {
                Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, loss.Error);
                Assert.Null(loss.CommittedPosition);
            }

            storage.ReleaseAll();
            await Eventually.HoldsAsync(() => master.Set<PieceSchema.Piece>().Get(2L) is not null,
                "The submitted write did not commit on the master.");
            Assert.Equal(0, master.Counters.PendingDeliveryBytes);
            Assert.Null(child.Set<PieceSchema.Piece>().Get(2L));
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Theory(Skip = ReplicationNodes.DeliveryPending)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_group_can_deliver_a_large_transaction_and_a_smaller_one_before_acknowledgement(int neighbor)
    {
        const int allowance = 2 * DeliveryStreamTests.Small;
        const int large = 180_000;
        var storage = new HeldPersistence();
        await using var master = await DeliveryMaster.OpenAsync(limit: allowance + neighbor,
            inputs: new EngineTestInputs { Persistence = storage });
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            AfterMasterLost = lost.SetResult,
        });
        using var pause = child.SuspendApplying();
        var source = master.Set<PieceSchema.Piece>();

        try
        {
            var first = PieceSchema.Of(1, 8);
            var second = PieceSchema.Of(2, 8, data: large);
            var third = PieceSchema.Of(3, 8);
            var preceding = source.InsertAsync(first).AsTask();
            await storage.NextAsync();
            var big = source.InsertAsync(second).AsTask();
            var small = source.InsertAsync(third).AsTask();
            await CountersWait.PreparedAsync(master, PieceTally.SlotBytesOf([first, second, third]));
            storage.ReleaseAll();
            await Task.WhenAll(preceding, big, small).WaitAsync(Bound);
            Assert.Equal(new[] { 1, 2 }, storage.Commits.Select(commit => commit.Count));
            Assert.Equal((await small).Position, master.Position);
            Assert.NotNull(source.Get(3L));

            if (neighbor < 0)
            {
                Assert.Equal(0, master.Counters.PendingDeliveryBytes);
                Assert.Equal(0, master.InspectHeld().DeliveryCapacityBytes);
                pause.Dispose();
                await lost.Task.WaitAsync(Bound);
            }
            else
            {
                Assert.Equal(large + 3 * DeliveryStreamTests.Small, master.Counters.PendingDeliveryBytes);
                pause.Dispose();
                await child.WaitForPositionAsync(master.Position, Bound);
                Assert.Equal(second.Data, child.Set<PieceSchema.Piece>().Get(2L)?.Data);
                Assert.NotNull(child.Set<PieceSchema.Piece>().Get(3L));
                await Eventually.HoldsAsync(() => master.Counters.PendingDeliveryBytes == 0,
                    "The child applied the whole group but the master still holds it.");
            }
        }
        finally
        {
            storage.ReleaseAll();
        }
    }
}
