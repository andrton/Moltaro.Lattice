using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine;

public sealed class ControlledTimeTests
{
    [Fact(Skip = "The controlled timer does not yet wait for callbacks in progress.")]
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
