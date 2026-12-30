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
}
