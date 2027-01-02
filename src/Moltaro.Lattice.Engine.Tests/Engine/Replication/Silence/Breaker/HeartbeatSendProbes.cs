using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// The timer that wakes the sender of a child for its next heartbeat, and the send of one
// (docs/design/milestone-1-engine-contract.md, "Heartbeats"; Child.Forwarding.ChildSender).
public sealed class HeartbeatSendProbes
{
    private static readonly TimeSpan SlowPeerTimeout = TimeSpan.FromSeconds(10);

    // Two timeouts of the master pass while the lock is held, as it is while the child applies a large change.
    [Fact]
    public async Task A_child_whose_lock_of_the_writes_is_held_for_many_intervals_sends_its_heartbeats()
    {
        var silence = new ControlledTime();
        var signs = new SignsOfLife();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { ChildSilenceTime = silence });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), Inputs(signs));
        await MasterWaitsAsync(silence);

        using (HeldWrites.Start(child.Parts!.Writes))
        {
            for (var interval = 1; interval <= 6; interval++)
            {
                await PassAnIntervalAsync(master, silence, signs, relay);
            }
        }

        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
    }

    // A notification of an earlier arm runs once between the sender's look at the clock and its next arm, and once while
    // it waits. Neither sends a heartbeat of its own, and neither costs the next one.
    [Fact]
    public async Task A_stale_notification_of_the_timer_sends_no_heartbeat_and_takes_none_away()
    {
        var silence = new ControlledTime();
        var signs = new SignsOfLife();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { ChildSilenceTime = silence });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), Inputs(signs));
        await PassAnIntervalAsync(master, silence, signs, relay);
        await signs.CountFromTheLastSendAsync();
        var stale = signs.Time.QueueNotification();
        signs.Time.OnNextTimestamp(stale);

        await PassAnIntervalAsync(master, silence, signs, relay);
        await signs.CountFromTheLastSendAsync();
        stale();
        await signs.CountFromTheLastSendAsync();
        Assert.Equal(2, Heartbeats(relay));

        await PassAnIntervalAsync(master, silence, signs, relay);
        await signs.CountFromTheLastSendAsync();
        Assert.Equal(3, Heartbeats(relay));
    }

    // The process or its machine stood still for a year.
    [Fact]
    public async Task A_child_whose_clock_jumps_far_sends_one_heartbeat_and_the_next_an_interval_later()
    {
        var silence = new ControlledTime();
        var signs = new SignsOfLife();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { ChildSilenceTime = silence });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(relay.Address), Inputs(signs));
        await Acknowledged.FirstAsync(master);
        await signs.CountFromTheLastSendAsync();

        LockWire.Advance(signs.Time, TimeSpan.FromDays(365));
        await Eventually.HoldsAsync(() => Heartbeats(relay) > 0, "The child sent no heartbeat after the jump of its clock.");
        for (var delivery = 0; delivery < 3; delivery++)
        {
            await signs.CountFromTheLastSendAsync();
            signs.Time.DeliverDueTimers();
        }

        await signs.CountFromTheLastSendAsync();
        Assert.Equal(1, Heartbeats(relay));
        await PassAnIntervalAsync(master, silence, signs, relay);
        Assert.Equal(2, Heartbeats(relay));
    }

    // The socket of the child, which is ready, does not take the heartbeat.
    [Theory]
    [InlineData("the child closes")]
    [InlineData("the master closes")]
    [InlineData("the link is cut")]
    [InlineData("the time of the send passes")]
    public async Task A_link_that_ends_while_a_heartbeat_waits_to_be_sent_leaves_no_timer(string end)
    {
        var signs = new SignsOfLife();
        var delivery = new ControlledTime();
        using var stalled = new HeldEngineCallback();
        var ready = false;
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = relay.Address,
            PeerSilenceTimeout = TimeSpan.FromDays(1),
            SlowPeerTimeout = SlowPeerTimeout,
        }, new EngineTestInputs
        {
            // Apart: the time of a send passes while no other sign of life comes due.
            ChildSilenceTime = signs.Time,
            DeliveryTime = delivery,
            BeforeChildSendAdmission = signs.Sending,
            ChildSocketSend = SendAsync,
        });
        await Acknowledged.FirstAsync(master);
        await signs.CountFromTheLastSendAsync();
        var following = child.FollowingTask!;
        LockWire.Advance(signs.Time, Interval);
        await stalled.ReachedAsync();

        switch (end)
        {
            case "the child closes":
                await BoundedWait.ForAsync(child.CloseAsync().AsTask(), "The close of the child");
                break;

            case "the master closes":
                await BoundedWait.ForAsync(master.CloseAsync().AsTask(), "The close of the master");
                break;

            case "the link is cut":
                relay.Cut();
                break;

            default:
                LockWire.Advance(delivery, SlowPeerTimeout - Tick);
                Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
                LockWire.Advance(delivery, Tick);
                break;
        }

        // The child tries to come back, on a timer of its own, until it closes.
        await BoundedWait.ForAsync(following, "The following of the child");
        await BoundedWait.ForAsync(child.CloseAsync().AsTask(), "The close of the child");
        Assert.Equal(0, signs.Time.LiveTimers);
        Assert.Equal(0, delivery.LiveTimers);
        await MasterServesAsync(master, children: 0);

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            var kind = LockWire.FirstFrame(bytes).Kind;
            ready |= kind == FrameKindEnum.Applied;
            if (ready && kind == FrameKindEnum.Heartbeat)
            {
                _ = stalled.HoldAsync();
                await Task.Delay(Timeout.Infinite, token);
            }

            return await socket.SendAsync(bytes, SocketFlags.None, token);
        }
    }

    private static EngineTestInputs Inputs(SignsOfLife signs) => new()
    {
        ChildSilenceTime = signs.Time,
        BeforeChildSendAdmission = signs.Sending,
    };
}
