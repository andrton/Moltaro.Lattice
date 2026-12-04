using Moltaro.Lattice.Measurements.Node.Runs;
using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Engine.Tests.Gate.Node;

// The recorder of a latency run is sized before the run, so that no list of it grows while the run is
// timed: each class has room for at least what the rates of the run offer over its duration, by the shares
// of the read mix (ReadMix) and the calls of a cycle of the write trace (WriteTrace).
public sealed class RecorderPresizingTests
{
    [Fact]
    public void Every_class_has_room_for_what_the_rates_of_the_run_offer()
    {
        var duration = TimeSpan.FromSeconds(600);
        var expected = LatencyRun.Expected(readsPerSecond: 10_000, viewsPerSecond: 1_000, cyclesPerSecond: 4, duration);

        // 80% by identifier, 15% by exact index, 5% ranges; 40 assignments and 8 saves and one batch a
        // cycle.
        Assert.True(expected[LatencyClassEnum.JudgedReads] >= 5_700_000);
        Assert.True(expected[LatencyClassEnum.IdentifierReads] >= 4_800_000);
        Assert.True(expected[LatencyClassEnum.ExactIndexReads] >= 900_000);
        Assert.True(expected[LatencyClassEnum.RangeReads] >= 300_000);
        Assert.True(expected[LatencyClassEnum.ViewReads] >= 600_000);
        Assert.True(expected[LatencyClassEnum.SingleRootWrites] >= 115_200);
        Assert.True(expected[LatencyClassEnum.Batches] >= 2_400);
    }
}
