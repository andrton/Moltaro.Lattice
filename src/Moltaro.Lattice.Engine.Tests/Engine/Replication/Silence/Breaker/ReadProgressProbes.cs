using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// The receive deadline of a ready child is decided by reading the clock, never by its timer: a timer that wakes with
// less than a millisecond left does not lose the master before the deadline, and arms again so that the master is
// lost within a millisecond after it. No timer of the reading is left once the link ends
// (Replication.ReadProgress; docs/work/epic-1/sprints/s34b.md, "B10, re-armed timers").
public sealed class ReadProgressProbes
{
    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);

    [Theory]
    [InlineData(1)]
    [InlineData(TimeSpan.TicksPerMillisecond - 1)]
    public async Task A_receive_timer_that_wakes_with_less_than_a_millisecond_left_loses_the_master_not_before_the_deadline_and_within_a_millisecond_after(long ticksLeft)
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = new ControlledTime(),
            DeliveryTime = new ControlledTime(),
        });

        // Behind a link the child stays without its master.
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs { SilenceTime = time });
        await AwaitReceiveAsync(time);
        var original = child.Position;

        time.Advance(DefaultTimeout - TimeSpan.FromTicks(ticksLeft));
        time.QueueNotification()();
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        Assert.True(time.HasTimerDueIn(Millisecond), "The receive timer was not armed again for a millisecond.");

        time.Advance(TimeSpan.FromTicks(ticksLeft));
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);

        time.Advance(Millisecond - TimeSpan.FromTicks(ticksLeft));
        Assert.Equal(1, time.DeliverDueTimers());
        await ExpectLossAsync(child, time, original);
    }

    // The link ends because the master closes, not by the deadline.
    [Fact]
    public async Task No_timer_of_the_reading_is_left_once_the_master_closes_the_link()
    {
        var time = new ControlledTime();
        var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = new ControlledTime(),
            DeliveryTime = new ControlledTime(),
        });
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { SilenceTime = time });
        await AwaitReceiveAsync(time);

        await master.DisposeAsync().AsTask().WaitAsync(Bound);
        await child.FollowingTask!.WaitAsync(Bound);
        Assert.Equal(LatticeConnectionStateEnum.Disconnected, child.GetLocalStatus().Connection);
        Assert.Equal(0, time.LiveTimers);
    }
}
