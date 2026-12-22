using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Positions.Breaker;

// B10: a wait whose timer wakes with less than a millisecond left reads the clock, waits again for a millisecond, and so
// ends neither before its deadline nor later than a millisecond after it; it arms its timer once more, not in a loop
// of zero waits (Replication.PeerDeadline.TimerDelay).
public sealed class EarlyNotificationProbes
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);

    [Theory]
    [InlineData(1)]
    [InlineData(TimeSpan.TicksPerMillisecond - 1)]
    public async Task A_position_wait_woken_with_less_than_a_millisecond_left_ends_not_before_its_deadline_and_within_a_millisecond_after(long ticksLeft)
    {
        var time = new ControlledTime();
        var clock = new PositionClock(1, ReadyLifecycle.Of(this), time);
        var waiting = clock.WaitAsync(clock.At(1), Second, CancellationToken.None).AsTask();
        await Eventually.HoldsAsync(() => time.ArmedTimers == 1, "The wait armed no timer.");
        var arms = time.ArmCount;

        time.Advance(Second - TimeSpan.FromTicks(ticksLeft));
        time.QueueNotification()();
        await Eventually.HoldsAsync(() => time.ArmCount > arms && time.ArmedTimers == 1, "The wait did not arm its timer again.");
        Assert.False(waiting.IsCompleted, "The wait ended before its deadline.");
        Assert.True(time.HasTimerDueIn(Millisecond), "The wait did not arm its timer again for a millisecond.");

        time.Advance(TimeSpan.FromTicks(ticksLeft));
        Assert.Equal(0, time.DeliverDueTimers());
        time.Advance(Millisecond - TimeSpan.FromTicks(ticksLeft));
        Assert.Equal(1, time.DeliverDueTimers());

        var failure = await Assert.ThrowsAsync<LatticeException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
        Assert.Equal(arms + 1, time.ArmCount);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(1, TimeSpan.TicksPerMillisecond)]
    [InlineData(TimeSpan.TicksPerMillisecond - 1, TimeSpan.TicksPerMillisecond)]
    [InlineData(TimeSpan.TicksPerMillisecond, TimeSpan.TicksPerMillisecond)]
    [InlineData(TimeSpan.TicksPerMillisecond + 1, TimeSpan.TicksPerMillisecond + 1)]
    public void A_timer_delay_is_zero_once_the_deadline_has_passed_and_otherwise_the_time_left_and_at_least_a_millisecond(long left, long delay)
    {
        Assert.Equal(TimeSpan.FromTicks(delay), PeerDeadline.TimerDelay(TimeSpan.FromTicks(left)));
    }
}
