using System.Globalization;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Measurements.Host;
using Moltaro.Lattice.Measurements.Manifests;
using Moltaro.Lattice.Measurements.Node.Reports;
using Moltaro.Lattice.Measurements.Reference;
using Moltaro.Lattice.Measurements.Report;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Node.Runs;

// The program of a node inside its container, which the driver starts with the run to make, the limits
// the container was given and the name of the file of its report, written into the folder of the host
// mounted at ReportMount:
//
//   node memory <cpus> <memory bytes> <side> <most collections> <report>
//                                            the side engine, String or Utf8 (MemoryRun)
//   node latency <cpus> <memory bytes> <reads a second> <readers> <views a second> <cycles a second>
//                <callers> <warm-up seconds> <seconds> <report>                               (LatencyRun)
//   node scaling <cpus> <memory bytes> <threads, separated by commas> <warm-up seconds> <seconds> <rounds>
//                <report>                                                                     (ScalingRun)
//
// Before its run the node observes its conditions: the runtime, the operating system, the processors it
// sees, memory.max, memory.swap.max and cpu.max of its control group, and the digest of the fixture. When
// the control group does not hold the limits it was given, it says why on its standard error and exits
// with 3 without running: a figure is never taken under other limits than the manifest's. Otherwise the
// report holds the observations and the result of the run. It prints no figure: the figures go into the
// report, which only the driver reads, and which the driver deletes once read unless the figures of a
// gate run were released. The arguments of each run are made here too, so that the driver and the node
// read them the same way.
internal static class NodeProgram
{
    // The first argument of the program that starts a node.
    public const string Mode = "node";

    // Where the node writes its report: the folder of the host that the driver mounts there.
    public const string ReportMount = "/reports";

    // The exit code of a node whose control group does not hold the limits it was given.
    public const int OtherLimits = 3;

    public static IReadOnlyList<string> MemoryArguments(NodeSettings settings, string side, string report) =>
        [Mode, "memory", .. Limits(settings), side, Text(settings.MostSettleCollections), report];

    public static IReadOnlyList<string> LatencyArguments(NodeSettings settings, string report) =>
    [
        Mode,
        "latency",
        .. Limits(settings),
        Text(settings.OfferedReadsPerSecond),
        Text(settings.ReaderThreads),
        Text(settings.OfferedViewsPerSecond),
        Text(settings.WriteCyclesPerSecond),
        Text(settings.WriteCallers),
        Text(settings.WarmUp.TotalSeconds),
        Text(settings.Duration.TotalSeconds),
        report,
    ];

    public static IReadOnlyList<string> ScalingArguments(NodeSettings settings, string report) =>
    [
        Mode,
        "scaling",
        .. Limits(settings),
        string.Join(',', settings.ScalingThreads.Select(threads => Text(threads))),
        Text(settings.ScalingWarmUp.TotalSeconds),
        Text(settings.ScalingDuration.TotalSeconds),
        Text(settings.ScalingRounds),
        report,
    ];

    // Makes the run the arguments after Mode name and writes its report. Returns 0 when it is written,
    // OtherLimits when the control group does not hold the limits given, 2 for a command line it does not
    // understand.
    public static async Task<int> RunAsync(string[] arguments)
    {
        if (arguments is not [var run, var cpus, var memory, .. var runArguments, var report])
        {
            return NotUnderstood(arguments);
        }

        var observed = Observe(Path.GetFileNameWithoutExtension(report));

        if (observed.Disagreement(new ContainerLimits(Number(cpus), Bytes(memory))) is { } disagreement)
        {
            Console.Error.WriteLine($"The control group of the node does not hold the limits it was given: {disagreement}.");

            return OtherLimits;
        }

        var path = Path.Combine(ReportMount, Path.GetFileName(report));

        switch ((run, runArguments))
        {
            case ("memory", [var side, var mostCollections]) when side is EngineSide.SideName or nameof(TextVariantEnum.String) or nameof(TextVariantEnum.Utf8):
                NodeJson.Write(path, new NodeReport<MemoryReport>(observed,
                    await MemoryRun.RunAsync(side, observed.FixtureDigest, Count(mostCollections), CancellationToken.None)));
                return 0;

            case ("latency", [var reads, var readers, var views, var cycles, var callers, var warmUp, var seconds]):
                NodeJson.Write(path, new NodeReport<LatencyRunResult>(observed, await LatencyRun.RunAsync(
                    Count(reads), Count(readers), Count(views), Count(cycles), Count(callers), Seconds(warmUp), Seconds(seconds), CancellationToken.None)));
                return 0;

            case ("scaling", [var threads, var warmUp, var seconds, var rounds]):
                NodeJson.Write(path, new NodeReport<ScalingReport>(observed, await ScalingRun.RunAsync(
                    [.. threads.Split(',').Select(Count)], Seconds(warmUp), Seconds(seconds), Count(rounds), CancellationToken.None)));
                return 0;

            default:
                return NotUnderstood(arguments);
        }
    }

    // What the node sees of the conditions of the run given, and the digest of the fixture it generates.
    private static ObservedConditions Observe(string run)
    {
        var schema = LatticeSchema.Compile(ReferenceFixture.SchemaJson);

        return new ObservedConditions(
            run,
            RuntimeInformation.FrameworkDescription,
            RuntimeInformation.OSDescription,
            Environment.ProcessorCount,
            ControlGroup.Value("memory.max"),
            ControlGroup.Value("memory.swap.max"),
            ControlGroup.Value("cpu.max"),
            ReferenceFixture.Digest(ReferenceFixture.Generate(schema)));
    }

    private static IEnumerable<string> Limits(NodeSettings settings) =>
        [Text(settings.Limits.Cpus), settings.Limits.MemoryBytes.ToString(CultureInfo.InvariantCulture)];

    private static int NotUnderstood(string[] arguments)
    {
        Console.Error.WriteLine($"The node does not understand: {string.Join(' ', arguments)}");

        return 2;
    }

    private static int Count(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    private static long Bytes(string text) => long.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    private static double Number(string text) => double.Parse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    private static TimeSpan Seconds(string text) => TimeSpan.FromSeconds(Number(text));

    private static string Text(double value) => value.ToString(CultureInfo.InvariantCulture);
}
