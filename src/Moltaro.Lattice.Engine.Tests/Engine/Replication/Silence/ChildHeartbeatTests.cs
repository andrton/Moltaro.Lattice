using Moltaro.Lattice.Engine.Tests.Replication;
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
    private const string Team = "department:42";

    // The child's own timeout makes a shorter or a longer interval than the master's; it only tells the master what to do.
    [Theory(Skip = Pending)]
    [InlineData(12)]
    [InlineData(86_400)]
    public async Task An_idle_child_sends_one_heartbeat_at_the_interval_its_master_asks_for_and_nothing_a_tick_before(int ownTimeoutInSeconds)
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { SilenceTime = new ControlledTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address, TimeSpan.FromSeconds(ownTimeoutInSeconds)),
            new EngineTestInputs { SilenceTime = time });
        await ChildIsIdleAsync(time, relay);
        var sent = relay.FromChild;

        time.Advance(Interval - Tick);
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.Equal(sent.Count, relay.FromChild.Count);

        time.Advance(Tick);
        time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => relay.FromChild.Count > sent.Count, "The idle child sent nothing at the end of the interval.");
        await ChildIsIdleAsync(time, relay);
        var heartbeat = Assert.Single(relay.FromChild.Skip(sent.Count));
        Assert.Equal(MasterSilence.Heartbeat(sent[^1].StreamSequence + 1).Bytes, heartbeat.Bytes);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
    }

    [Fact(Skip = Pending)]
    public async Task Whatever_a_child_sends_starts_its_interval_again()
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { SilenceTime = new ControlledTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), new EngineTestInputs { SilenceTime = time });
        await ChildIsIdleAsync(time, relay);
        time.Advance(Interval - Tick);

        await using var held = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);

        await ChildIsIdleAsync(time, relay);
        time.Advance(Interval - Tick);
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.Equal(0, Heartbeats(relay));
        time.Advance(Tick);
        time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => Heartbeats(relay) == 1, "The idle child sent no heartbeat an interval after its request.");
    }

    // Five timeouts of the master.
    [Fact(Skip = Pending)]
    public async Task An_idle_child_outlives_many_timeouts_and_keeps_its_exclusive_lock_and_its_heartbeats_move_no_position_and_repeat_no_acknowledgement()
    {
        var silence = new ControlledTime();
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { SilenceTime = silence });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), new EngineTestInputs { SilenceTime = time });
        await using var held = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        await MasterWaitsAsync(silence);
        await ChildIsIdleAsync(time, relay);
        var position = master.Position;
        var acknowledged = Acknowledged.By(relay);

        for (var interval = 1; interval <= 15; interval++)
        {
            await PassAnIntervalAsync(silence, time, relay);
            Assert.Equal(interval, Heartbeats(relay));
        }

        Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
        Assert.False(held.LockLostToken.IsCancellationRequested);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        Assert.Equal(position, master.Position);
        Assert.Equal(position, child.Position);
        Assert.Equal(acknowledged, Acknowledged.By(relay));
    }

    // Two timeouts of the master pass while the child holds back a change it received. The master's clock of delivery
    // stands still, so the age of that change does not end the child.
    [Theory(Skip = Pending)]
    [InlineData("suspension")]
    [InlineData("memory")]
    public async Task A_child_that_cannot_apply_a_change_yet_stays_connected_by_its_heartbeats_and_applies_it_later(string pause)
    {
        var silence = new ControlledTime();
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema),
            new EngineTestInputs { SilenceTime = silence, DeliveryTime = new ControlledTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address, memoryLimit: 4L * Segment), new EngineTestInputs
        {
            SilenceTime = time,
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
            await PassAnIntervalAsync(silence, time, relay);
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
        var time = new ControlledTime();
        var delivery = new ControlledTime();
        var options = MasterOptions(PieceSchema.Schema);
        await using var master = await ReplicationNodes.OpenMasterAsync(options, new EngineTestInputs { SilenceTime = silence, DeliveryTime = delivery });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), new EngineTestInputs { SilenceTime = time });
        await MasterWaitsAsync(silence);
        using var stopped = child.SuspendApplying();
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await PassAnIntervalAsync(silence, time, relay);

        delivery.Advance(options.SlowPeerTimeout - Tick);
        delivery.DeliverDueTimers();
        await PassAnIntervalAsync(silence, time, relay);
        Assert.True(master.Counters.PendingDeliveryBytes > 0);

        delivery.Advance(Tick);
        delivery.DeliverDueTimers();
        await MasterServesAsync(master, children: 0);
        Assert.Equal(0, master.Counters.PendingDeliveryBytes);
    }
}
