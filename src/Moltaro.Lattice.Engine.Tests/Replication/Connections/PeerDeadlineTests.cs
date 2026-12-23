using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// A timer armed with the time left to a deadline is armed for at least a millisecond, and the deadline is decided by
// reading the clock: here the deadline of a send, whose notification the clock of the test delivers early.
public sealed class PeerDeadlineTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);

    [Theory]
    [InlineData(1)]
    [InlineData(TimeSpan.TicksPerMillisecond - 1)]
    public void A_notification_with_less_than_a_millisecond_left_does_not_end_the_wait_before_its_deadline_and_ends_it_within_a_millisecond_after(long ticksLeft)
    {
        var time = new ControlledTime();
        var resets = 0;
        using var deadline = new PeerDeadline(time, Interval, () => resets++);
        deadline.Start();

        time.Advance(Interval - TimeSpan.FromTicks(ticksLeft));
        time.QueueNotification()();
        Assert.Equal(0, resets);
        Assert.True(time.HasTimerDueIn(Millisecond), "The timer was not armed again for a millisecond.");

        time.Advance(Millisecond);
        Assert.Equal(1, time.DeliverDueTimers());
        Assert.Equal(1, resets);
    }
}
