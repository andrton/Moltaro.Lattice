using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine;

public sealed class ControlledTimeTests
{
    [Fact]
    public void A_move_that_waits_for_timers_is_made_with_the_end_of_the_last_of_them()
    {
        var time = new ControlledTime();
        var step = TimeSpan.FromSeconds(20);
        var waitedFor = new object();
        ITimer Arm(object state) => time.CreateTimer(_ => { }, state, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
        using var other = Arm(new object());
        var first = Arm(waitedFor);
        var moving = time.AdvanceOnceEndedAsync(step, state => state == waitedFor);
        var second = Arm(waitedFor);

        first.Dispose();
        Assert.Equal((false, 0), (moving.IsCompleted, time.GetTimestamp()));
        second.Dispose();
        Assert.Equal((true, step.Ticks), (moving.IsCompleted, time.GetTimestamp()));

        // With no such timer at once, and only once each.
        Assert.True(time.AdvanceOnceEndedAsync(step, state => state == waitedFor).IsCompleted);
        Arm(waitedFor).Dispose();
        Assert.Equal(2 * step.Ticks, time.GetTimestamp());
    }

    [Fact]
    public void A_timer_that_is_to_fail_is_not_made_and_no_other_fails()
    {
        var time = new ControlledTime();
        var failure = new InvalidOperationException("No timer could be made.");
        var failing = new object();
        ITimer Arm(object state) => time.CreateTimer(_ => { }, state, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
        var failed = time.FailNextTimerAsync(state => state == failing, failure);

        using var other = Arm(new object());
        Assert.False(failed.IsCompleted);
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => Arm(failing)));
        Assert.True(failed.IsCompleted);
        Assert.Equal(1, time.LiveTimers);
        using var later = Arm(failing);
        Assert.Equal(2, time.LiveTimers);
    }

    [Fact]
    public async Task Asynchronous_disposal_waits_for_every_running_callback_and_prevents_rearming()
    {
        var time = new ControlledTime();
        using var due = new HeldEngineCallback();
        using var queued = new HeldEngineCallback();
        var calls = 0;
        using var timer = time.CreateTimer(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                due.Hold();
            }
            else
            {
                queued.Hold();
            }
        }, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        var stale = time.QueueNotification();
        var delivering = Task.Run(time.DeliverDueTimers);
        await due.ReachedAsync(delivering);
        var notifying = Task.Run(stale);
        await queued.ReachedAsync(notifying);

        var draining = timer.DisposeAsync().AsTask();
        Assert.False(draining.IsCompleted);
        due.Release();
        Assert.Equal(1, await delivering.WaitAsync(Bound));
        Assert.False(queued.HasContinued);
        Assert.False(draining.IsCompleted);
        queued.Release();
        await Task.WhenAll(notifying, draining).WaitAsync(Bound);

        // A test can still invoke its saved notification to exercise stale
        // callback guards, but the timer can never arm or fire again.
        stale();
        Assert.Equal(3, calls);
        Assert.False(timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.Equal(0, time.LiveTimers);
    }
}
