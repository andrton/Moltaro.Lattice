using System.Globalization;
using Moltaro.Lattice.Measurements.Manifests;
using Moltaro.Lattice.Measurements.Node.Reports;
using Moltaro.Lattice.Measurements.Reference;
using Moltaro.Lattice.Measurements.Sides;

namespace Moltaro.Lattice.Measurements.Node.Runs;

// The program of a node inside its container, which the driver starts with the run to make and the name
// of the file of its report, written into the folder of the host mounted at ReportMount:
//
//   node memory <side> <report>              the side engine, String or Utf8 (MemoryRun)
//   node latency <reads a second> <readers> <views a second> <cycles a second> <callers> <warm-up seconds>
//                <seconds> <report>          (LatencyRun)
//   node scaling <threads, separated by commas> <warm-up seconds> <seconds> <rounds> <report> (ScalingRun)
//
// It prints no figure: the figures go into the report, which only the driver reads. The arguments of each
// run are made here too, so that the driver and the node read them the same way.
internal static class NodeProgram
{
    // The first argument of the program that starts a node.
    public const string Mode = "node";

    // Where the node writes its report: the folder of the host that the driver mounts there.
    public const string ReportMount = "/reports";

    public static IReadOnlyList<string> MemoryArguments(string side, string report) => [Mode, "memory", side, report];

    public static IReadOnlyList<string> LatencyArguments(NodeSettings settings, string report) =>
    [
        Mode,
        "latency",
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
        string.Join(',', settings.ScalingThreads.Select(threads => Text(threads))),
        Text(settings.ScalingWarmUp.TotalSeconds),
        Text(settings.ScalingDuration.TotalSeconds),
        Text(settings.ScalingRounds),
        report,
    ];

    // Makes the run the arguments after Mode name and writes its report. Returns 0 when it is written, 2
    // for a command line it does not understand.
    public static async Task<int> RunAsync(IReadOnlyList<string> arguments)
    {
        switch (arguments)
        {
            case ["memory", var side, var report] when side is EngineSide.SideName or nameof(TextVariantEnum.String) or nameof(TextVariantEnum.Utf8):
                NodeJson.Write(ReportPath(report), await MemoryRun.RunAsync(side, CancellationToken.None));
                return 0;

            case ["latency", var reads, var readers, var views, var cycles, var callers, var warmUp, var seconds, var report]:
                NodeJson.Write(ReportPath(report), await LatencyRun.RunAsync(
                    Count(reads), Count(readers), Count(views), Count(cycles), Count(callers), Seconds(warmUp), Seconds(seconds), CancellationToken.None));
                return 0;

            case ["scaling", var threads, var warmUp, var seconds, var rounds, var report]:
                NodeJson.Write(ReportPath(report), await ScalingRun.RunAsync(
                    [.. threads.Split(',').Select(Count)], Seconds(warmUp), Seconds(seconds), Count(rounds), CancellationToken.None));
                return 0;

            default:
                Console.Error.WriteLine($"The node does not understand: {string.Join(' ', arguments)}");
                return 2;
        }
    }

    // A report is a file name in the mounted folder, never a path elsewhere.
    private static string ReportPath(string report) => Path.Combine(ReportMount, Path.GetFileName(report));

    private static int Count(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    private static TimeSpan Seconds(string text) => TimeSpan.FromSeconds(double.Parse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));

    private static string Text(double value) => value.ToString(CultureInfo.InvariantCulture);
}
