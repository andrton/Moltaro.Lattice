using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Machine;
using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Engine.Tests.Gate;

// Results of the single-node runs made up for the tests of the report, each figure a number that appears
// nowhere else in a report, so that a test can say whether the report printed it. They describe no run.
internal static class SyntheticResults
{
    // The managed and the native bytes of the engine, and the managed bytes of each variant.
    public const long EngineManaged = 600_000_017;

    public const long EngineNative = 123_456_789;

    public const long StringManaged = 987_654_323;

    public const long Utf8Managed = 976_543_211;

    // The p99 of the judged reads: 4,321.7 microseconds.
    public static readonly TimeSpan JudgedP99 = TimeSpan.FromTicks(43_217);

    public const long Offered = 7_777_777;

    public const double ScaledReads = 98_765.4;

    public static GateResults Of()
    {
        var footprints = new List<SideFootprint>();

        foreach (var phase in Enum.GetValues<FootprintPhaseEnum>())
        {
            footprints.Add(SideFootprint.Of("engine", phase, EngineManaged, EngineNative, new Dictionary<FootprintComponentEnum, long>()));
            footprints.Add(SideFootprint.Of("String", phase, StringManaged, 0, new Dictionary<FootprintComponentEnum, long>()));
            footprints.Add(SideFootprint.Of("Utf8", phase, Utf8Managed, 0, new Dictionary<FootprintComponentEnum, long>()));
        }

        var judged = new LatencySummary(Offered, Offered - 2, 1, 1, TimeSpan.FromTicks(1_234), TimeSpan.FromTicks(2_345), JudgedP99, TimeSpan.FromTicks(98_761));
        var latencies = Enum.GetValues<LatencyClassEnum>().ToDictionary(latencyClass => latencyClass,
            latencyClass => latencyClass == LatencyClassEnum.JudgedReads ? judged : new LatencySummary(0, 0, 0, 0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));

        return new GateResults("single-node", "lattice-node:test", new MachineVerdict([]), footprints, latencies, [new ScalingPoint(4, ScaledReads)]);
    }

    // The figures of Of as a report prints them released: bytes as whole numbers, times in microseconds
    // with one decimal.
    public static IReadOnlyList<string> Printed => ["600000017", "723456806", "987654323", "976543211", "4321.7", "7777777", "98765.4"];
}
