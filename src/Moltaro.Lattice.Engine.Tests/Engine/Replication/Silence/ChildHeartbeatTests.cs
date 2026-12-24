using Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// The sign of life of a ready child: a Heartbeat after each interval without a send, a third of what its master waits
// (docs/design/milestone-1-engine-contract.md, "Heartbeats"). It keeps the connection and what depends on it, and says
// nothing else.
public sealed class ChildHeartbeatTests
{
    // The child's own timeout makes a shorter or a longer interval than the master's; it only tells the master what to do.
    // The interval measured to the tick begins with a heartbeat: what wakes a child within one makes it set its timer anew,
    // to the millisecond.
    [Theory(Skip = Pending)]
    [InlineData(12)]
    [InlineData(86_400)]
    public async Task An_idle_child_sends_one_heartbeat_at_the_interval_its_master_asks_for_and_nothing_a_tick_before(int ownTimeoutInSeconds)
    {
        var silence = new ControlledTime();
        var signs = new SignsOfLife();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { ChildSilenceTime = silence });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address, TimeSpan.FromSeconds(ownTimeoutInSeconds)), new EngineTestInputs
        {
            ChildSilenceTime = signs.Time,
            SilenceTime = new ControlledTime(),
            BeforeChildSendAdmission = signs.Sending,
        });
        await PassAnIntervalAsync(silence, signs, relay);
        await signs.CountFromTheLastSendAsync();
        var sent = relay.FromChild;

        signs.Time.Advance(Interval - Tick);
        Assert.Equal(0, signs.Time.DeliverDueTimers());
        Assert.Equal(sent.Count, relay.FromChild.Count);

        signs.Time.Advance(Tick);
        signs.Time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => relay.FromChild.Count > sent.Count, "The idle child sent nothing at the end of the interval.");
        await signs.CountFromTheLastSendAsync();
        var heartbeat = Assert.Single(relay.FromChild.Skip(sent.Count));
        Assert.Equal(MasterSilence.Heartbeat(sent[^1].StreamSequence + 1).Bytes, heartbeat.Bytes);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
    }

    // A tick before the interval the child sends something else; almost another interval later it still waits, for a tick,
    // which its timer rounds to a millisecond.
    [Theory(Skip = Pending)]
    [InlineData("acknowledgement")]
    [InlineData("request")]
    public async Task Whatever_a_child_sends_starts_its_interval_again(string sending)
    {
        var silence = new ControlledTime();
        var signs = new SignsOfLife();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { ChildSilenceTime = silence });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), Inputs(signs));
        await PassAnIntervalAsync(silence, signs, relay);
        await signs.CountFromTheLastSendAsync();
        var sent = relay.FromChild.Count;
        signs.Time.Advance(Interval - Tick);

        if (sending == "request")
        {
            Assert.NotNull(await child.Locks.TryAcquireExclusiveAsync(LockWire.Team).AsTask().WaitAsync(Bound));
        }
        else
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
            await Eventually.HoldsAsync(() => relay.FromChild.Count > sent, "The child did not acknowledge the change.");
        }

        await signs.CountFromTheLastSendAsync();
        signs.Time.Advance(Interval - Tick);
        signs.Time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => signs.Time.HasTimerDueIn(Tick) || signs.Time.HasTimerDueIn(TimeSpan.FromMilliseconds(1)),
            "The child does not wait for the end of an interval since its last send.");
        Assert.Equal(1, Heartbeats(relay));
    }

    // An interval passes in the send of each frame but the last, and another between it and the next frame, once the
    // child has noted the time of the send.
    [Fact(Skip = Pending)]
    public async Task A_child_whose_request_takes_longer_than_the_interval_puts_no_heartbeat_between_its_frames()
    {
        var signs = new SignsOfLife();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { ChildSilenceTime = new ControlledTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), new EngineTestInputs
        {
            ChildSilenceTime = signs.Time,
            BeforeChildSendAdmission = bytes =>
            {
                signs.Sending(bytes);
                if (WireFrame.TryTake(bytes.Span, out var frame) && frame.Kind == FrameKindEnum.WriteRequest && !frame.EndsABody)
                {
                    PassAnInterval();
                    signs.Time.OnNextTimestamp(PassAnInterval);
                }
            },
        });
        await signs.CountFromTheLastSendAsync();

        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8, data: 4 * Protocol.MaxDataPayload)).AsTask();

        await Eventually.HoldsAsync(() => writing.IsCompleted, "The write of the child did not end.");
        var kinds = relay.FromChild.Select(frame => frame.Kind).ToList();
        var request = kinds[kinds.IndexOf(FrameKindEnum.WriteRequest)..(kinds.LastIndexOf(FrameKindEnum.WriteRequest) + 1)];
        Assert.True(request.Count > 2, "The request did not span several frames.");
        Assert.All(request, kind => Assert.Equal(FrameKindEnum.WriteRequest, kind));
        Assert.True((await writing).Changed);

        void PassAnInterval()
        {
            signs.Time.Advance(Interval);
            signs.Time.DeliverDueTimers();
        }
    }

    // Five timeouts of the master.
    [Fact(Skip = Pending)]
    public async Task An_idle_child_outlives_many_timeouts_and_keeps_its_exclusive_lock_and_its_heartbeats_move_no_position_and_repeat_no_acknowledgement()
    {
        var silence = new ControlledTime();
        var signs = new SignsOfLife();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { ChildSilenceTime = silence });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), Inputs(signs));
        await MasterWaitsAsync(silence);
        var acknowledged = Assert.Single(Acknowledged.By(relay));
        await using var held = await child.Locks.AcquireExclusiveAsync(LockWire.Team).AsTask().WaitAsync(Bound);
        var position = master.Position;

        for (var interval = 1; interval <= 15; interval++)
        {
            await PassAnIntervalAsync(silence, signs, relay);
            Assert.Equal(interval, Heartbeats(relay));
        }

        Assert.Null(await master.Locks.TryAcquireSharedAsync(LockWire.Team));
        Assert.False(held.LockLostToken.IsCancellationRequested);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        Assert.Equal(position, master.Position);
        Assert.Equal(position, child.Position);
        Assert.Equal([acknowledged], Acknowledged.By(relay));
    }

    // Two timeouts of the master pass while the child holds back a change it received. The master's clock of delivery
    // stands still, so the age of that change does not end the child.
    [Theory(Skip = Pending)]
    [InlineData("suspension")]
    [InlineData("memory")]
    public async Task A_child_that_cannot_apply_a_change_yet_stays_connected_by_its_heartbeats_and_applies_it_later(string pause)
    {
        var silence = new ControlledTime();
        var signs = new SignsOfLife();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema),
            new EngineTestInputs { ChildSilenceTime = silence, DeliveryTime = new ControlledTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address, memoryLimit: 4L * Segment), new EngineTestInputs
        {
            ChildSilenceTime = signs.Time,
            BeforeChildSendAdmission = signs.Sending,
            DisableBackgroundMaintenance = true,
            ObserveChildPressure = _ => paused.TrySetResult(),
            AfterChildApplicationSuspended = () => paused.TrySetResult(),
        });
        await MasterWaitsAsync(silence);
        using var stopped = pause == "memory" ? LeaveAbout(child, 0, out _) : child.SuspendApplying();
        var change = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 16));
        await paused.Task.WaitAsync(Bound);

        for (var interval = 1; interval <= 6; interval++)
        {
            await PassAnIntervalAsync(silence, signs, relay);
        }

        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        Assert.NotEqual(change.Position, child.Position);
        stopped.Dispose();
        await child.WaitForPositionAsync(change.Position, Bound);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
    }

    // The suspended child is alive, and its change grows as old as a child may leave it.
    [Fact(Skip = Pending)]
    public async Task A_heartbeat_gives_a_child_no_more_time_to_confirm_a_change()
    {
        var silence = new ControlledTime();
        var signs = new SignsOfLife();
        var delivery = new ControlledTime();
        var options = MasterOptions(PieceSchema.Schema);
        await using var master = await ReplicationNodes.OpenMasterAsync(options, new EngineTestInputs { ChildSilenceTime = silence, DeliveryTime = delivery });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), Inputs(signs));
        await MasterWaitsAsync(silence);
        using var stopped = child.SuspendApplying();
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await PassAnIntervalAsync(silence, signs, relay);
        await Eventually.HoldsAsync(() => delivery.TimersDueIn(options.SlowPeerTimeout) == 1 && delivery.ArmedTimers == 1,
            "The master does not count the age of the change alone.");

        delivery.Advance(options.SlowPeerTimeout - Tick);
        delivery.DeliverDueTimers();
        await PassAnIntervalAsync(silence, signs, relay);
        Assert.True(master.Counters.PendingDeliveryBytes > 0);

        delivery.Advance(Tick);
        delivery.DeliverDueTimers();
        await MasterServesAsync(master, children: 0);
        Assert.Equal(0, master.Counters.PendingDeliveryBytes);
    }

    private static EngineTestInputs Inputs(SignsOfLife signs) => new()
    {
        ChildSilenceTime = signs.Time,
        BeforeChildSendAdmission = signs.Sending,
    };
}
