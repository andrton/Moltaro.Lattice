using System.Globalization;
using Moltaro.Lattice.Measurements.Footprint;

namespace Moltaro.Lattice.Measurements.Report;

// The report of the single-node runs: per side and phase the total and the components, the ratios against
// each text variant and the verdict of the memory gate, the latencies by class with their counts, the
// scaling, the result of the check of the machine, the image and the manifest. Bytes are written as whole
// numbers without separators, times in microseconds with one decimal.
//
// No measured figure is printed before the managed reference has been reviewed as an honest baseline:
// without releaseFigures the report writes "withheld" in place of every figure, the bytes, the ratios,
// the verdict, the latencies, the counts and the scaling alike.
internal static class GateReport
{
    // What the report writes in place of a figure before the figures are released.
    public const string Withheld = "withheld";

    public static IReadOnlyList<string> Render(GateResults results, bool releaseFigures)
    {
        ArgumentNullException.ThrowIfNull(results);

        var lines = new List<string>
        {
            $"Single-node runs under the manifest {results.Manifest}, image {results.Image}",
            $"Figures: {(releaseFigures ? "released" : Withheld + " until the managed reference has been reviewed as an honest baseline")}",
            "",
            $"Check of the machine: {Machine(results)}",
            "",
            $"Memory gate G1: the engine at most {MemoryGate.MostEnginePercent}% of each text variant of the managed reference, after load and after churn",
        };

        foreach (var footprint in results.Footprints)
        {
            lines.Add($"  {footprint.Side} {footprint.Phase}: total {Bytes(footprint.TotalBytes, releaseFigures)}, " +
                $"managed retained {Bytes(footprint.ManagedRetainedBytes, releaseFigures)}, native granted {Bytes(footprint.NativeGrantedBytes, releaseFigures)}");
            lines.Add("    " + string.Join(", ", footprint.Components.Select(component => $"{component.Kind} {Bytes(component.Bytes, releaseFigures)}")));
        }

        lines.AddRange(Verdict(results, releaseFigures));
        lines.Add("");
        lines.Add("Early figure of the small-read gate G2, latencies in microseconds from the scheduled start:");

        foreach (var (latencyClass, summary) in (results.LatencyRuns.LastOrDefault()?.Classes ?? new Dictionary<LatencyClassEnum, LatencySummary>()).OrderBy(pair => pair.Key))
        {
            lines.Add(releaseFigures
                ? $"  {latencyClass}: offered {summary.Offered}, completed {summary.Completed}, refused {summary.Refused}, uncertain {summary.Uncertain}; " +
                  $"p50 {Micro(summary.P50)}, p95 {Micro(summary.P95)}, p99 {Micro(summary.P99)}, max {Micro(summary.Maximum)}"
                : $"  {latencyClass}: {Withheld}");
        }

        lines.Add("");
        lines.Add("Scaling of the read mix in closed loop, reads a second by reader threads:");

        foreach (var point in results.Scaling)
        {
            lines.Add($"  {point.Threads} threads: {(releaseFigures ? point.ReadsPerSecond.ToString("0.0", CultureInfo.InvariantCulture) : Withheld)}");
        }

        return lines;
    }

    // The totals of the process of every side at every phase, beside the gate and never in its ratio:
    // the resident set and, inside a container, the current and the peak charge of its control group.
    // Without releaseFigures every figure is withheld.
    public static IReadOnlyList<string> RenderTotals(IReadOnlyList<(string Side, FootprintPhaseEnum Phase, ProcessTotals Totals)> totals,
        bool releaseFigures)
    {
        ArgumentNullException.ThrowIfNull(totals);

        var lines = new List<string> { "Totals of the processes, not in the ratio:" };

        foreach (var (side, phase, process) in totals)
        {
            lines.Add($"  {side} {phase}: resident {Bytes(process.ResidentBytes, releaseFigures)}, " +
                $"memory.current {Group(process.GroupCurrentBytes, releaseFigures)}, memory.peak {Group(process.GroupPeakBytes, releaseFigures)}");
        }

        return lines;
    }

    private static string Group(long? bytes, bool releaseFigures) => bytes is { } value ? Bytes(value, releaseFigures) : "not in a control group";

    private static string Machine(GateResults results) => results.MachineChecks.LastOrDefault() switch
    {
        null => "not run",
        { Admitted: true } => "admitted",
        var verdict => "refused: " + string.Join("; ", verdict.Refusals.Select(refusal => $"{refusal.Kind}, {refusal.Reason}")),
    };

    // The ratios and the verdict, computed only once the figures are released.
    private static IEnumerable<string> Verdict(GateResults results, bool releaseFigures)
    {
        if (!releaseFigures)
        {
            yield return $"  Ratios and verdict: {Withheld}";
            yield break;
        }

        if (results.Footprints.Count == 0)
        {
            yield return "  Ratios and verdict: no footprint was measured";
            yield break;
        }

        var verdict = MemoryGate.Decide(results.Footprints);

        foreach (var ratio in verdict.Ratios)
        {
            var percent = 100.0 * ratio.EngineBytes / ratio.ReferenceBytes;

            yield return $"  {ratio.Phase} against {ratio.Reference}: engine {ratio.EngineBytes}, reference {ratio.ReferenceBytes}, " +
                $"{percent.ToString("0.0", CultureInfo.InvariantCulture)}%, {(ratio.Passed ? "passes" : "fails")}";
        }

        yield return $"  G1 {(verdict.Passed ? "passes" : "fails")}";
    }

    private static string Bytes(long bytes, bool releaseFigures) =>
        releaseFigures ? bytes.ToString(CultureInfo.InvariantCulture) : Withheld;

    // A time in microseconds with one decimal.
    private static string Micro(TimeSpan time) => (time.Ticks / 10.0).ToString("0.0", CultureInfo.InvariantCulture);
}
