using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Engine.Tests.Gate.Report;

// The verdict of the memory gate G1 (docs/design/performance-requirements.md, "Accepted retained data
// memory target"): it passes only when the engine is at most 75% of each text variant of the managed
// reference, String and Utf8, after load and after churn; of several runs the engine's largest total is
// taken and each variant's smallest. Synthetic figures; no side is measured here.
public sealed class MemoryGateTests
{
    [Theory(Skip = GateHarness.NotBuilt)]
    [InlineData(2_999, true)]
    [InlineData(3_000, true)]
    [InlineData(3_001, false)]
    public void The_engine_passes_at_75_percent_of_the_reference_and_fails_above(long engine, bool passed)
    {
        var verdict = MemoryGate.Decide(Footprints(engine, engine, 4_000, 4_000, 4_000, 4_000));

        Assert.Equal(passed, verdict.Passed);
        Assert.Equal(4, verdict.Ratios.Count);
        Assert.All(verdict.Ratios, ratio => Assert.Equal(passed, ratio.Passed));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_verdict_holds_a_ratio_for_each_variant_at_each_phase()
    {
        var verdict = MemoryGate.Decide(Footprints(3_000, 3_000, 4_000, 4_000, 4_000, 4_000));

        Assert.Equal(
            [(FootprintPhaseEnum.AfterLoad, "String"), (FootprintPhaseEnum.AfterLoad, "Utf8"), (FootprintPhaseEnum.AfterChurn, "String"), (FootprintPhaseEnum.AfterChurn, "Utf8")],
            verdict.Ratios.Select(ratio => (ratio.Phase, ratio.Reference)));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void One_variant_that_fails_at_one_phase_fails_the_gate()
    {
        // After churn the Utf8 variant is 3,999 bytes: the engine's 3,000 is above 75% of it.
        var verdict = MemoryGate.Decide(Footprints(3_000, 3_000, 4_000, 4_000, 4_000, 3_999));

        Assert.False(verdict.Passed);

        var failed = Assert.Single(verdict.Ratios, ratio => !ratio.Passed);
        Assert.Equal(FootprintPhaseEnum.AfterChurn, failed.Phase);
        Assert.Equal("Utf8", failed.Reference);
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void Of_several_runs_the_largest_engine_and_the_smallest_reference_are_compared()
    {
        var engineSpread = Footprints(2_900, 2_900, 4_000, 4_000, 4_000, 4_000)
            .Concat([Footprint("engine", FootprintPhaseEnum.AfterLoad, 3_100)]).ToList();
        var referenceSpread = Footprints(3_000, 3_000, 4_200, 4_200, 4_200, 4_200)
            .Concat([Footprint("String", FootprintPhaseEnum.AfterChurn, 3_990)]).ToList();

        Assert.False(MemoryGate.Decide(engineSpread).Passed);
        Assert.False(MemoryGate.Decide(referenceSpread).Passed);

        var ratio = MemoryGate.Decide(engineSpread).Ratios.First(ratio => ratio.Phase == FootprintPhaseEnum.AfterLoad);
        Assert.Equal(3_100, ratio.EngineBytes);
        Assert.Equal(4_000, ratio.ReferenceBytes);
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void Footprints_without_a_side_at_a_phase_are_refused()
    {
        var footprints = Footprints(3_000, 3_000, 4_000, 4_000, 4_000, 4_000)
            .Where(footprint => !(footprint.Side == "Utf8" && footprint.Phase == FootprintPhaseEnum.AfterChurn)).ToList();

        Assert.Throws<ArgumentException>(() => MemoryGate.Decide(footprints));
    }

    // One run of the three sides at both phases, with the totals given.
    private static List<SideFootprint> Footprints(long engineLoad, long engineChurn, long stringLoad, long stringChurn, long utf8Load, long utf8Churn) =>
    [
        Footprint("engine", FootprintPhaseEnum.AfterLoad, engineLoad),
        Footprint("engine", FootprintPhaseEnum.AfterChurn, engineChurn),
        Footprint("String", FootprintPhaseEnum.AfterLoad, stringLoad),
        Footprint("String", FootprintPhaseEnum.AfterChurn, stringChurn),
        Footprint("Utf8", FootprintPhaseEnum.AfterLoad, utf8Load),
        Footprint("Utf8", FootprintPhaseEnum.AfterChurn, utf8Churn),
    ];

    private static SideFootprint Footprint(string side, FootprintPhaseEnum phase, long total) =>
        SideFootprint.Of(side, phase, total, 0, new Dictionary<FootprintComponentEnum, long>());
}
