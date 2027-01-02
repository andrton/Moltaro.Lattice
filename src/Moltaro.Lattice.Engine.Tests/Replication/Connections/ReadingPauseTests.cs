using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// The bound of a pause of the reading (docs/design/milestone-1-engine-contract.md, "A pause of the reading"), on a clock
// of the test: the count grows while the reading pauses and a send waits, and falls at any other time.
public sealed class ReadingPauseTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Quarter = Interval / 4;

    private readonly ControlledTime _time = new();
    private int _resets;

    [Fact]
    public void A_connection_whose_sends_wait_through_a_pause_is_reset_at_the_interval_and_not_just_before_it()
    {
        using var pause = Create();
        pause.Begin(_time.GetTimestamp());
        pause.BeginWait();

        Pass(Interval - Tick);
        Assert.Equal(0, _resets);

        Pass(Tick);
        Assert.Equal(1, _resets);
    }

    // A send that is taken and a pause that ends between two waits take no time here.
    [Fact]
    public void A_new_send_and_a_new_pause_do_not_start_the_count_again()
    {
        using var pause = Create();

        for (var quarter = 1; quarter <= 4; quarter++)
        {
            Assert.Equal(0, _resets);
            pause.Begin(_time.GetTimestamp());
            pause.BeginWait();
            Pass(Quarter);
            pause.EndWait();
            pause.End();
        }

        Assert.Equal(1, _resets);
    }

    // A healthy child on a link that the stream just fills: a send waits nearly always, whatever the reading does.
    [Fact]
    public void Short_pauses_between_longer_times_without_one_never_add_up_while_a_send_waits_throughout()
    {
        using var pause = Create();
        pause.BeginWait();

        // The pauses together last twice the interval.
        for (var index = 0; index < 8; index++)
        {
            pause.Begin(_time.GetTimestamp());
            Pass(Quarter);
            pause.End();
            Pass(Quarter + Tick);
        }

        Assert.Equal(0, _resets);
    }

    [Fact]
    public void Short_waits_between_longer_times_without_one_never_add_up_while_the_reading_pauses_throughout()
    {
        using var pause = Create();
        pause.Begin(_time.GetTimestamp());

        for (var index = 0; index < 8; index++)
        {
            pause.BeginWait();
            Pass(Quarter);
            pause.EndWait();
            Pass(Quarter + Tick);
        }

        Assert.Equal(0, _resets);
    }

    private ReadingPause Create() => new(_time, Interval, () => _resets++);

    private void Pass(TimeSpan elapsed)
    {
        _time.Advance(elapsed);
        _time.DeliverDueTimers();
    }
}
