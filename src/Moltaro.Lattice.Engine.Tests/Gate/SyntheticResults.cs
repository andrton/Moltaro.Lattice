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

    // The p99 of the judged reads of the second latency run, the largest of both runs: 4,321.7
    // microseconds.
    public static readonly TimeSpan JudgedP99 = TimeSpan.FromTicks(43_217);

    public const long Offered = 7_777_777;

    public const double ScaledReads = 98_765.4;

    // The first of the two latency runs: its judged reads have a smaller p99 than the second's, 3,210.9
    // microseconds, and the largest maximum of both runs, 12,345.6 microseconds.
    public static readonly TimeSpan FirstJudgedP99 = TimeSpan.FromTicks(32_109);

    public static readonly TimeSpan FirstJudgedMaximum = TimeSpan.FromTicks(123_456);

    // The p99 of the reads by identifier of the second run: 2,468.1 microseconds.
    public static readonly TimeSpan IdentifierP99 = TimeSpan.FromTicks(24_681);

    // The second round of the scaling at the same number of threads, smaller than the first.
    public const double SmallerScaledReads = 91_234.5;

    // The p99 of the lateness of the wake-ups of the issuing threads: 13.7 microseconds.
    public static readonly TimeSpan WakeLatenessP99 = TimeSpan.FromTicks(137);

    // What the node observed of its runtime, and the text of the manifest.
    public const string ObservedRuntime = ".NET 10.0.15 of the synthetic node";

    // What the driver observed of the host and its Docker engine.
    public const string Host = "Docker Engine of the synthetic host";

    public const string ManifestText = "{ \"Name\": \"single-node\", \"Note\": \"the text of the synthetic manifest\" }";

    public static GateResults Of()
    {
        var footprints = new List<SideFootprint>();

        foreach (var phase in Enum.GetValues<FootprintPhaseEnum>())
        {
            footprints.Add(SideFootprint.Of("engine", phase, EngineManaged, EngineNative, new Dictionary<FootprintComponentEnum, long>()));
            footprints.Add(SideFootprint.Of("String", phase, StringManaged, 0, new Dictionary<FootprintComponentEnum, long>()));
            footprints.Add(SideFootprint.Of("Utf8", phase, Utf8Managed, 0, new Dictionary<FootprintComponentEnum, long>()));
        }

        var first = new LatencySummary(Offered, Offered - 2, 1, 1, TimeSpan.FromTicks(1_111), TimeSpan.FromTicks(2_222), FirstJudgedP99, FirstJudgedMaximum);
        var second = new LatencySummary(Offered, Offered - 2, 1, 1, TimeSpan.FromTicks(1_234), TimeSpan.FromTicks(2_345), JudgedP99, TimeSpan.FromTicks(98_761));
        var identifier = new LatencySummary(1_000, 1_000, 0, 0, TimeSpan.FromTicks(1_000), TimeSpan.FromTicks(2_000), IdentifierP99, TimeSpan.FromTicks(30_000));
        var overhead = new IssuingOverhead(1_000_000, TimeSpan.FromTicks(31), WakeLatenessP99, TimeSpan.FromTicks(4_321), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(600));
        var observed = new ObservedConditions("memory-1-engine", ObservedRuntime, "Linux of the synthetic node", 8, "2147483648", "0", "800000 100000", "digest-of-the-fixture");

        return new GateResults(
            "single-node",
            ManifestText,
            "lattice-node:test",
            Host,
            [new MachineVerdict([])],
            [observed],
            footprints,
            [new LatencyRunResult(Classes(first, null), overhead), new LatencyRunResult(Classes(second, identifier), overhead)],
            [new ScalingPoint(1, 4, ScaledReads), new ScalingPoint(2, 4, SmallerScaledReads)]);
    }

    // The classes of one run: the judged reads given, the reads by identifier given or none, and nothing
    // in the others.
    private static Dictionary<LatencyClassEnum, LatencySummary> Classes(LatencySummary judged, LatencySummary? identifier) =>
        Enum.GetValues<LatencyClassEnum>().ToDictionary(latencyClass => latencyClass, latencyClass => latencyClass switch
        {
            LatencyClassEnum.JudgedReads => judged,
            LatencyClassEnum.IdentifierReads when identifier is not null => identifier,
            _ => new LatencySummary(0, 0, 0, 0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero),
        });

    // The figures of Of as a report prints them released: bytes as whole numbers, times in microseconds
    // with one decimal.
    public static IReadOnlyList<string> Printed => ["600000017", "723456806", "987654323", "976543211", "4321.7", "7777777", "98765.4"];
}
