using System.Collections.Concurrent;
using System.Reflection;
using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// The clocks an instance is given (EngineTestInputs.Time): a test that names one leaves none on the time of the machine.
public sealed class TestClockTests
{
    // Every clock of a part, so that one that is added obeys the rule or fails here.
    private static readonly PropertyInfo[] Parts = [.. typeof(EngineTestInputs).GetProperties()
        .Where(input => input.PropertyType == typeof(TimeProvider) && input.Name != nameof(EngineTestInputs.Time))];

    [Fact]
    public void An_instance_whose_test_names_no_clock_is_given_none()
    {
        var inputs = new EngineTestInputs { DeliveryTime = null };

        Assert.NotEmpty(Parts);
        Assert.All(Parts, part => Assert.Null(part.GetValue(inputs)));
    }

    [Fact]
    public void A_clock_a_test_does_not_name_follows_Time_and_one_it_names_does_not()
    {
        var time = new ControlledTime();
        foreach (var named in Parts)
        {
            var inputs = new EngineTestInputs { Time = time };
            named.SetValue(inputs, TimeProvider.System);

            Assert.All(Parts, part => Assert.Same(part == named ? TimeProvider.System : time, part.GetValue(inputs)));
        }
    }

    [Fact]
    public void A_clock_a_test_does_not_name_stands_still_when_it_names_another_and_no_Time()
    {
        var time = new ControlledTime();
        foreach (var named in Parts)
        {
            var inputs = new EngineTestInputs();
            named.SetValue(inputs, time);

            Assert.Same(time, named.GetValue(inputs));
            Assert.All(Parts.Where(part => part != named), part => Assert.IsType<StillTime>(part.GetValue(inputs)));
        }
    }

    [Fact]
    public async Task No_timer_of_a_clock_that_stands_still_falls_due()
    {
        var still = new StillTime();
        var (timestamp, now) = (still.GetTimestamp(), still.GetUtcNow());
        using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(1), still);
        using var due = new CancellationTokenSource(TimeSpan.FromMilliseconds(1));

        await Eventually.HoldsAsync(() => due.IsCancellationRequested, "A timer of the machine did not fall due.");

        Assert.False(wait.IsCancellationRequested, "A timer of a clock that stands still fell due.");
        Assert.Equal((timestamp, now), (still.GetTimestamp(), still.GetUtcNow()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_timer_armed_for_no_time_fires_once_on_the_pool_also_on_a_clock_that_stands_still(bool changed)
    {
        var fired = new ConcurrentQueue<bool>();
        var due = changed ? Timeout.InfiniteTimeSpan : TimeSpan.Zero;

        // On a thread of its own, so that a callback on the thread of the caller would not be one of the pool.
        var timer = await OwnThread.Run(() =>
        {
            var armed = new StillTime().CreateTimer(_ => fired.Enqueue(Thread.CurrentThread.IsThreadPoolThread), state: null, due, Timeout.InfiniteTimeSpan);
            Assert.True(!changed || armed.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
            return armed;
        });

        await Eventually.HoldsAsync(() => !fired.IsEmpty, "A timer armed for no time did not fire.");
        await timer.DisposeAsync();
        Assert.True(Assert.Single(fired), "The timer fired outside the pool.");
    }

    [Fact]
    public void A_timer_that_was_disposed_takes_no_change_on_a_clock_that_stands_still()
    {
        var timer = new StillTime().CreateTimer(_ => { }, state: null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        timer.Dispose();

        Assert.False(timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan));
        Assert.False(timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
    }
}
