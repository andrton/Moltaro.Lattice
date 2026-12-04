using Moltaro.Lattice.Measurements.Node.Runs;

namespace Moltaro.Lattice.Engine.Tests.Gate.Node;

// How late the issuing threads woke, as the overhead of a latency run reports it: counted in buckets of
// one microsecond, a rank is the nearest rank of the bucket, a wake-up later than the last bucket counts
// in it, and the exact maximum is kept apart. The streams' counts add up. No clock is read here.
public sealed class WakeUpLatenessTests
{
    [Fact]
    public void A_rank_is_the_nearest_rank_to_the_microsecond_and_the_maximum_is_exact()
    {
        var lateness = new WakeUpLateness();

        for (var microseconds = 1; microseconds <= 100; microseconds++)
        {
            lateness.Add(microseconds * 1_000L + 400);
        }

        Assert.Equal(100, lateness.Count);
        Assert.Equal(TimeSpan.FromMicroseconds(50), lateness.Rank(50));
        Assert.Equal(TimeSpan.FromMicroseconds(99), lateness.Rank(99));
        Assert.Equal(TimeSpan.FromTicks(1_004), lateness.Maximum);
    }

    [Fact]
    public void A_wake_up_later_than_the_buckets_counts_in_the_last_and_keeps_its_exact_maximum()
    {
        var lateness = new WakeUpLateness();

        lateness.Add(25_000_000);

        Assert.Equal(TimeSpan.FromMilliseconds(10), lateness.Rank(99));
        Assert.Equal(TimeSpan.FromMilliseconds(25), lateness.Maximum);
    }

    [Fact]
    public void The_lateness_of_several_streams_adds_up()
    {
        var first = new WakeUpLateness();
        var second = new WakeUpLateness();

        first.Add(1_000);
        second.Add(3_000);
        second.Add(5_000);
        first.Merge(second);

        Assert.Equal(3, first.Count);
        Assert.Equal(TimeSpan.FromMicroseconds(3), first.Rank(50));
        Assert.Equal(TimeSpan.FromMicroseconds(5), first.Maximum);
    }

    [Fact]
    public void No_wake_up_is_no_lateness()
    {
        var lateness = new WakeUpLateness();

        Assert.Equal(0, lateness.Count);
        Assert.Equal(TimeSpan.Zero, lateness.Rank(99));
        Assert.Equal(TimeSpan.Zero, lateness.Maximum);
    }
}
