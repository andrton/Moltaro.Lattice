using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

public sealed class DeliveryWriteTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delivery_age_starts_when_the_database_position_becomes_visible(bool afterPosition)
    {
        var time = new ControlledTime();
        var timeout = TimeSpan.FromSeconds(4);
        await using var master = await DeliveryMaster.OpenAsync(timeout: timeout,
            inputs: new EngineTestInputs { DeliveryTime = time });
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The relay passes one connection, so the child stays away once its master has given it up.
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address,
            new EngineTestInputs { Time = new StillTime(), AfterMasterLost = () => lost.TrySetResult() });
        await Acknowledged.FirstAsync(master);
        using var pause = child.SuspendApplying();
        await Eventually.HoldsAsync(() => time.ArmedTimers == 0, "The master still has a pending send.");

        var point = afterPosition ? PublicationPointEnum.AfterPosition : PublicationPointEnum.BeforePosition;
        master.ArmPublicationSwitch(point, () => time.Advance(timeout));
        var committed = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        Assert.Equal(committed.Position, master.Position);
        Assert.Equal(timeout.Ticks, time.GetTimestamp());

        // Time spent before publication leaves the full interval for application.
        // Time spent afterwards counts, even before a timer callback can run.
        if (!afterPosition)
        {
            time.Advance(timeout - Tick);
            time.DeliverDueTimers();
            Assert.Equal(DeliveryStreamTests.Small, master.Counters.PendingDeliveryBytes);
            time.Advance(Tick);
            time.DeliverDueTimers();
        }

        Assert.Equal(0, master.Counters.PendingDeliveryBytes);
        Assert.Equal(0, master.InspectHeld().DeliveryCapacityBytes);
        Assert.Equal(0, master.InspectHeld().DeliveryMetadataCapacityBytes);
        pause.Dispose();
        await lost.Task.WaitAsync(Bound);
    }

    [Fact]
    public async Task Delivery_age_includes_the_time_spent_notifying_position_waiters()
    {
        var time = new ControlledTime();
        var waitTime = new ControlledTime();
        var timeout = TimeSpan.FromSeconds(4);
        var held = new HeldMasterSend(FrameKindEnum.Transaction, static () => { });
        await using var master = await DeliveryMaster.OpenAsync(timeout: timeout, inputs: new EngineTestInputs
        {
            DeliveryTime = time,

            // Apart: its reading, under the lock of the writes, is the moment at which the age of the delivery passes.
            PositionWaitTime = waitTime,
            BeforeMasterSend = held.WaitAsync,
        });

        // The relay passes one connection, so the child stays away once its master has given it up.
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { Time = new StillTime() });
        var parts = master.Parts!;

        // Applied frames are ordered. Once the seed is acknowledged, no delayed
        // initial Applied can release the next claim in place of publication.
        var seed = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8)).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(seed.Position, Bound).AsTask().WaitAsync(Bound);
        await Eventually.HoldsAsync(() =>
        {
            lock (parts.Writes)
            {
                return parts.Delivery.CursorCount == 1 && parts.Delivery.PendingBytes == 0 && time.ArmedTimers == 0;
            }
        }, "The master did not receive the seed acknowledgement from its one child.");

        using var pause = child.SuspendApplying();
        var target = parts.Clock.At(parts.Clock.Sequence + 1);
        var waiting = master.WaitForPositionAsync(target, Bound).AsTask();
        Assert.False(waiting.IsCompleted);

        // A registered waiter makes Publish sample the position clock just after
        // storing the sequence, before it returns to the rest of publication.
        var visible = false;
        waitTime.OnNextTimestamp(() =>
        {
            visible = parts.Writes.IsHeldByCurrentThread && master.Position == target;
            time.Advance(timeout);
        });

        // Neither the sender nor a timer notification may release the claim for us.
        using (held)
        {
            var committed = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
            Assert.Equal(target, committed.Position);
            Assert.True(visible);
            Assert.Equal(timeout.Ticks, time.GetTimestamp());
            lock (parts.Writes)
            {
                Assert.Equal(0, parts.Delivery.CursorCount);
                Assert.Equal(0, parts.Delivery.PendingBytes);
                Assert.Equal(0, parts.Delivery.CapacityBytes);
                Assert.Equal(0, parts.Delivery.MetadataCapacityBytes);
            }

            await waiting.WaitAsync(Bound);
        }
    }

    [Theory]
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
        var application = new ControlledTime(afterFirstTimer: waitingForApplication.SetResult);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs { PositionWaitTime = application });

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
            if (replied)
            {
                await child.FollowingTask!.WaitAsync(Bound);
                Assert.False(writing.IsCompleted);
                application.Advance(Bound);
                Assert.Equal(1, application.DeliverDueTimers());
            }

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

    [Fact]
    public async Task The_next_publication_in_the_same_group_sees_no_history_for_the_evicted_child()
    {
        const int small = DeliveryStreamTests.Small;
        var storage = new HeldPersistence();
        await using var master = await DeliveryMaster.OpenAsync(limit: small,
            inputs: new EngineTestInputs { Persistence = storage });
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        using var pause = child.SuspendApplying();
        var source = master.Set<PieceSchema.Piece>();
        var observations = new List<(int Cursors, long Pending, int Blocks, long Capacity)>();

        try
        {
            var first = PieceSchema.Of(1, 8);
            var preceding = source.InsertAsync(first).AsTask();
            await storage.NextAsync();
            PieceSchema.Piece[] group = [PieceSchema.Of(2, 8), PieceSchema.Of(3, 8), PieceSchema.Of(4, 8, data: 180_000)];
            var writes = group.Select(piece => source.InsertAsync(piece).AsTask()).ToArray();
            await CountersWait.PreparedAsync(master, PieceTally.SlotBytesOf([first, .. group]));
            master.ArmPublicationSwitch(PublicationPointEnum.BeforePosition, Observe);
            storage.ReleaseAll();
            await Task.WhenAll([preceding, .. writes]).WaitAsync(Bound);

            // The first grouped write fills the allowance. The second crosses it. Even
            // while encoding the third, no block may remain for that sole subscriber.
            Assert.Equal(new[] { 1, 3 }, storage.Commits.Select(commit => commit.Count));
            Assert.Equal(4, observations.Count);
            Assert.Equal(1, observations[2].Cursors);
            Assert.Equal(2 * small, observations[2].Pending);
            Assert.True(observations[2].Blocks > 0);
            Assert.Equal((0, 0L, 0, 0L), observations[3]);
            Assert.NotNull(source.Get(4L));
        }
        finally
        {
            storage.ReleaseAll();
        }

        void Observe()
        {
            var tail = master.Parts!.Delivery;
            observations.Add((tail.CursorCount, tail.PendingBytes, DeliveryInventory.Blocks(tail).Length, tail.CapacityBytes));
            if (observations.Count < 4)
            {
                master.ArmPublicationSwitch(PublicationPointEnum.BeforePosition, Observe);
            }
        }
    }

    [Theory]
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

        // The relay passes one connection, so the child stays away once its master has given it up.
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs
        {
            AfterMasterLost = () => lost.TrySetResult(),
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
                await child.WaitForPositionAsync(master.Position, Bound).AsTask().WaitAsync(Bound);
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
