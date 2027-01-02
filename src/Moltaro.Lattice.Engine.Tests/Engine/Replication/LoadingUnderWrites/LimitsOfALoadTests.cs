using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryStreamTests;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.LoadingPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites;

// What ends a child that loads, and when: the bytes it lacks, its silence and a send that stands still in the base, but not
// the age of a change (docs/design/milestone-1-engine-contract.md, "The tail of the children", "Waiting"). From its first
// Applied on every rule of a child that follows holds for it.
public sealed class LimitsOfALoadTests
{
    private static readonly TimeSpan Timeout = new LatticeDatabaseOptions().SlowPeerTimeout;

    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    // Four changes, of which one counts beside the limit. The child gives signs of life for an hour and says nothing else.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task A_child_that_gives_signs_of_life_and_does_not_become_ready_is_ended_by_the_first_byte_beyond_the_limit_and_by_nothing_before(bool durable, int beyond)
    {
        await using var nodes = await OpenAsync(durable, limit: 3 * Small);
        await nodes.LoadAsync();
        await nodes.WriteAsync(2);
        for (var passed = TimeSpan.Zero; passed < Hour; passed += SilenceTimeout - Tick)
        {
            Pass(nodes.Delivery, SilenceTimeout - Tick);
            Pass(nodes.Silence, SilenceTimeout - (2 * Tick));
            await nodes.HeartbeatAsync();
        }

        await nodes.WriteAsync(2, Small + beyond);

        await ExpectTheByteDecidesAsync(nodes, beyond);
    }

    // The child reads nothing, so the master stands in the middle of its base.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task A_child_in_its_base_is_ended_by_the_first_byte_beyond_the_limit(bool durable, int beyond)
    {
        await using var nodes = await OpenAsync(durable, limit: 3 * Small, largeBase: true);
        await nodes.StandInBaseAsync();

        await nodes.WriteAsync(2);
        await nodes.WriteAsync(2, Small + beyond);

        Assert.Equal(1 - beyond, nodes.Master.Counters.ActiveCaptures);
        if (beyond == 0)
        {
            await nodes.ReceiveLoadAsync();
        }

        await ExpectTheByteDecidesAsync(nodes, beyond);
    }

    // The change is an hour old when the child becomes ready, and a second Applied of the same position confirms nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_that_confirms_no_change_after_its_first_Applied_is_ended_SlowPeerTimeout_after_it_and_not_a_tick_before(bool durable)
    {
        await using var nodes = await OpenAsync(durable);
        await nodes.LoadAsync();
        await nodes.WriteAsync(1);
        await nodes.Peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction);
        Pass(nodes.Delivery, Hour);
        Assert.Equal(1, nodes.Cursors);

        await nodes.ConfirmAsync(nodes.Loaded.Sequence);
        Pass(nodes.Delivery, Timeout / 2);
        await nodes.ConfirmAsync(nodes.Loaded.Sequence);

        Pass(nodes.Delivery, (Timeout / 2) - Tick);
        Assert.Equal(1, nodes.Cursors);
        Pass(nodes.Delivery, Tick);
        Assert.Equal(0, nodes.Cursors);
        Assert.False(await nodes.Peer.EndedInOrderAsync(), "The master ended the child in order, not by a reset.");
    }

    // A sign of life of the master has no change behind it, so only the deadline of its send can end the child.
    [Theory]
    [InlineData(FrameKindEnum.Heartbeat)]
    [InlineData(FrameKindEnum.Transaction)]
    public async Task A_send_that_stood_still_during_the_build_has_a_whole_SlowPeerTimeout_from_the_first_Applied_on(ushort kind)
    {
        using var held = new HeldMasterSend((FrameKindEnum)kind);
        await using var nodes = await OpenAsync(durable: false, beforeSend: held.WaitAsync);
        await nodes.LoadAsync();
        if ((FrameKindEnum)kind == FrameKindEnum.Transaction)
        {
            await nodes.WriteAsync(1);
        }
        else
        {
            await nodes.Sends.AdvanceOnceArmedAsync(MasterSilence.DefaultInterval, MasterSilence.DefaultInterval);
        }

        await held.EnteredAsync();
        Pass(nodes.Delivery, Hour);
        Assert.False(held.Interrupted, "The master gave up a send to a child that builds its indexes.");

        await nodes.ConfirmAsync(nodes.Loaded.Sequence);
        Pass(nodes.Delivery, Timeout - Tick);
        Assert.False(held.Interrupted, "The send had less than a whole timeout from the first Applied on.");
        Pass(nodes.Delivery, Tick);
        await held.CancelledAsync();
        held.Dispose();
    }

    // Both have been sent the change, and neither confirms it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Of_a_child_that_loads_and_one_that_follows_the_one_that_follows_is_ended_at_its_time_and_the_other_stays(bool loadsFirst)
    {
        await using var nodes = await OpenAsync(durable: false);
        if (loadsFirst)
        {
            await nodes.LoadAsync();
        }

        var following = await nodes.AskAsync(Guid.NewGuid());
        await following.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        await nodes.ConfirmAsync(following, nodes.Loaded.Sequence);
        if (!loadsFirst)
        {
            await nodes.LoadAsync();
        }

        await nodes.WriteAsync(1);
        await following.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction);

        Pass(nodes.Delivery, Timeout - Tick);
        Assert.Equal(2, nodes.Cursors);
        Pass(nodes.Delivery, Tick);
        Assert.Equal(1, nodes.Cursors);
        Assert.False(await following.EndedInOrderAsync(), "The master ended the child in order, not by a reset.");
        Pass(nodes.Delivery, Hour);
        Assert.Equal(1, nodes.Cursors);
        Assert.True(nodes.Master.Counters.PendingDeliveryBytes > 0);
        if (loadsFirst)
        {
            return;
        }

        await nodes.Peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction);
        await nodes.ConfirmAsync(nodes.Master.Position.Sequence);
        Assert.Equal((1, 0L), (nodes.Cursors, nodes.Master.Counters.PendingDeliveryBytes));
    }

    // The master takes a loaded child for lost at the end of its connection, or of its silence. What it lacks waits for it
    // from then on, whatever the age of the change, and a child that came back in time has only what is left of that time.
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task A_child_lost_after_its_load_can_come_back_for_SlowPeerTimeout_from_its_loss_and_never_counts_as_loading_again(bool durable, bool silent, bool inTime)
    {
        await using var nodes = await OpenAsync(durable);
        await nodes.LoadAsync();
        await nodes.WriteAsync(1);
        Pass(nodes.Delivery, Hour);
        if (silent)
        {
            await MasterWaitsAsync(nodes.Silence);
            PassAllButATick(nodes.Silence, SilenceTimeout);
            Assert.Equal((1, 0), (nodes.Cursors, nodes.Claims));
            PassTheLastTick(nodes.Silence);
        }
        else
        {
            nodes.Peer.Reset();
        }

        await Eventually.HoldsAsync(() => nodes.Claims == 1, "The master holds nothing for the loaded child it lost.");
        Pass(nodes.Delivery, Timeout / 2);
        if (inTime)
        {
            var frames = await nodes.ComeBackAsync(frame => frame.Kind == FrameKindEnum.Transaction);
            Assert.DoesNotContain(frames, frame => frame.Kind is FrameKindEnum.Schema or FrameKindEnum.Blocks);
            Assert.Equal((1, 0), (nodes.Cursors, nodes.Claims));
        }

        Pass(nodes.Delivery, (Timeout / 2) - Tick);
        Assert.Equal(1, nodes.Cursors);
        Pass(nodes.Delivery, Tick);
        Assert.Equal((0, 0L), (nodes.Cursors, nodes.Master.Counters.PendingDeliveryBytes));
        if (inTime)
        {
            Assert.False(await nodes.Peer.EndedInOrderAsync(), "The master ended the child in order, not by a reset.");
        }
        else
        {
            await nodes.ComeBackAsync(frame => frame.Kind == FrameKindEnum.Refuse);
        }
    }

    // It has nothing it could come back with.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_lost_in_its_base_leaves_nothing_behind(bool durable)
    {
        await using var nodes = await OpenAsync(durable, largeBase: true);
        await nodes.StandInBaseAsync();
        await nodes.WriteAsync(1);

        nodes.Peer.Reset();

        await Eventually.HoldsAsync(() => nodes.Cursors == 0, "The master still holds changes for a child that was lost in its base.");
        Assert.Equal((0L, 0), (nodes.Master.Counters.PendingDeliveryBytes, nodes.Master.Counters.ActiveCaptures));
    }

    // At the limit the child becomes ready and gets everything. Beyond it nothing is left of the child on the master.
    private static async Task ExpectTheByteDecidesAsync(LoadingPeer nodes, int beyond)
    {
        if (beyond == 0)
        {
            Assert.Equal((1, 4L * Small), (nodes.Cursors, nodes.Master.Counters.PendingDeliveryBytes));
            var received = 0;
            await nodes.Peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.Transaction && ++received == 4);
            await nodes.ConfirmAsync(nodes.Master.Position.Sequence);
            Assert.Equal((1, 0L), (nodes.Cursors, nodes.Master.Counters.PendingDeliveryBytes));
            return;
        }

        Assert.Equal((0, 0L), (nodes.Cursors, nodes.Master.Counters.PendingDeliveryBytes));
        Assert.False(await nodes.Peer.EndedInOrderAsync(), "The master ended the child in order, not by a reset.");
    }
}
