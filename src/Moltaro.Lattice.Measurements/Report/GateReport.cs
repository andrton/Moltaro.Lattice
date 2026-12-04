using System.Globalization;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Machine;
using Moltaro.Lattice.Measurements.Reference;

namespace Moltaro.Lattice.Measurements.Report;

// The report of the single-node runs: the check of the machine before each container, what each node
// observed of its conditions, what the managed reference holds; per side and phase the total and the
// components, the ratios against each text variant and the verdict of the memory gate; every latency run
// by class with the lateness of its wake-ups, which is inside each of its latencies, then the early
// figure and the counts of all runs; the processor time of the issuing threads; the scaling by round; and
// the whole manifest. Bytes are written as whole numbers without separators, times in microseconds with
// one decimal.
//
// No measured figure of a side is printed before the managed reference has been reviewed as an honest
// baseline: without releaseFigures the report writes "withheld" in place of every figure, the bytes, the
// ratios, the verdict, the latencies, the counts and the scaling alike, and of the lateness of the
// wake-ups the count and the maximum. What describes the harness and its conditions is printed either
// way: the observed conditions, the median and the p99 of the lateness, the processor time of issuing
// and the manifest.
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
            $"Host: {results.Host}",
            $"Figures: {(releaseFigures ? "released" : Withheld + " until the managed reference has been reviewed as an honest baseline")}",
            "",
            $"Check of the machine: {Checks(results.MachineChecks)}",
            "",
            "Observed by the nodes:",
        };

        lines.AddRange(results.Observed.Select(Observed));
        lines.Add("");
        lines.Add("The managed reference:");
        lines.AddRange(ManagedReference.Description.Select(sentence => "  " + sentence));
        lines.Add("");
        lines.Add($"Memory gate G1: the engine at most {MemoryGate.MostEnginePercent}% of each text variant of the managed reference, after load and after churn");

        foreach (var footprint in results.Footprints)
        {
            lines.Add($"  {footprint.Side} {footprint.Phase}: total {Bytes(footprint.TotalBytes, releaseFigures)}, " +
                $"managed retained {Bytes(footprint.ManagedRetainedBytes, releaseFigures)}, native granted {Bytes(footprint.NativeGrantedBytes, releaseFigures)}");
            lines.Add("    " + string.Join(", ", footprint.Components.Select(component => $"{component.Kind} {Bytes(component.Bytes, releaseFigures)}")));
        }

        lines.AddRange(Verdict(results, releaseFigures));
        lines.Add("");
        lines.Add("Early figure of the small-read gate G2, latencies in microseconds from the scheduled start. Each latency includes " +
            "the lateness of the wake-up that issued it, which is given under the lines of each run:");
        lines.AddRange(Runs(results.LatencyRuns, releaseFigures));
        lines.Add("  Admitted: the operations the node did not refuse. One MemoryOnly node refuses an operation only when it is made " +
            "and keeps no queue that drops one later, so every admitted operation either completed or ended uncertain.");
        lines.Add("");
        lines.Add("Overhead of the issuing threads inside the container. The lateness of the wake-ups under each run holds the wake-up " +
            "of the harness, pauses of the runtime and the scheduling of the container. The processor time below is the harness's alone " +
            "but not all of it: the processor time of each sleep and wake-up is counted with the operation it issued, not here:");

        for (var run = 0; run < results.LatencyRuns.Count; run++)
        {
            lines.Add(Processor(run + 1, results.LatencyRuns[run].Overhead));
        }

        lines.Add("");
        lines.Add("Scaling of the read mix in closed loop, reads a second by reader threads, over the rounds:");
        lines.AddRange(Scaling(results.Scaling, releaseFigures));
        lines.Add("");
        lines.Add($"Manifest {results.Manifest}:");
        lines.Add(results.ManifestText.TrimEnd());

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

    // The check runs before every container of a gate run, and the run stops at the first refusal.
    private static string Checks(IReadOnlyList<MachineVerdict> checks)
    {
        if (checks.Count == 0)
        {
            return "not run";
        }

        if (checks[^1] is { Admitted: false } refused)
        {
            return $"refused before container {checks.Count}: " +
                string.Join("; ", refused.Refusals.Select(refusal => $"{refusal.Kind}, {refusal.Reason}"));
        }

        return $"admitted before each of {checks.Count} containers";
    }

    private static string Observed(ObservedConditions observed) =>
        $"  {observed.Run}: {observed.Runtime}, {observed.OperatingSystem}, {observed.Processors} processors, " +
        $"memory.max {Group(observed.MemoryMax)}, memory.swap.max {Group(observed.SwapMax)}, cpu.max {Group(observed.CpuMax)}, " +
        $"fixture digest {observed.FixtureDigest}, expected {ReferenceFixture.ExpectedDigest}";

    private static string Group(string? value) => value ?? "not in a control group";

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

            yield return $"  {ratio.Phase} against {ratio.Reference}: the engine's largest {ratio.EngineBytes} " +
                $"against the variant's smallest {ratio.ReferenceBytes}, {percent.ToString("0.0", CultureInfo.InvariantCulture)}%, " +
                $"{(ratio.Passed ? "passes" : "fails")}";
        }

        yield return $"  G1 {(verdict.Passed ? "passes" : "fails")}";
    }

    // Each run with the lines of its classes and the lateness of its wake-ups under them; then, over all
    // runs, each class's early figure, which is the run with the largest p99 (the first of equal ones), and
    // the counts of all runs with the largest maximum.
    private static IEnumerable<string> Runs(IReadOnlyList<LatencyRunResult> runs, bool releaseFigures)
    {
        if (runs.Count == 0)
        {
            yield return "  no latency run";
            yield break;
        }

        for (var run = 0; run < runs.Count; run++)
        {
            yield return $"  Run {run + 1}:";

            foreach (var (latencyClass, summary) in runs[run].Classes.OrderBy(pair => pair.Key))
            {
                yield return releaseFigures
                    ? $"    {latencyClass}: offered {summary.Offered}, admitted {summary.Admitted}, completed {summary.Completed}, " +
                      $"refused {summary.Refused}, uncertain {summary.Uncertain}; p50 {Micro(summary.P50)}, p95 {Micro(summary.P95)}, " +
                      $"p99 {Micro(summary.P99)}, max {Micro(summary.Maximum)}"
                    : $"    {latencyClass}: {Withheld}";
            }

            yield return "    " + Lateness(runs[run].Overhead, releaseFigures);
        }

        yield return "  All runs:";

        foreach (var latencyClass in Enum.GetValues<LatencyClassEnum>())
        {
            if (!releaseFigures)
            {
                yield return $"    {latencyClass}: {Withheld}";
                continue;
            }

            var summaries = runs.Select(run => run.Classes[latencyClass]).ToList();
            var early = 0;

            for (var run = 1; run < summaries.Count; run++)
            {
                if (summaries[run].P99 > summaries[early].P99)
                {
                    early = run;
                }
            }

            yield return $"    {latencyClass}: early figure: run {early + 1}, the largest p99 of {summaries.Count} runs; " +
                $"offered {summaries.Sum(summary => summary.Offered)}, admitted {summaries.Sum(summary => summary.Admitted)}, " +
                $"completed {summaries.Sum(summary => summary.Completed)}, refused {summaries.Sum(summary => summary.Refused)}, " +
                $"uncertain {summaries.Sum(summary => summary.Uncertain)}; the largest maximum {Micro(summaries.Max(summary => summary.Maximum))}";
        }
    }

    // How late the wake-ups of a run came. The count of wake-ups and the largest lateness say something of
    // the engine, how many operations a stream reached in time and the longest pause, so they wait for the
    // release; the median and the p99 are printed either way.
    private static string Lateness(IssuingOverhead overhead, bool releaseFigures)
    {
        var ranks = $"late by p50 {Micro(overhead.LatenessP50)}, p99 {Micro(overhead.LatenessP99)}";

        return releaseFigures
            ? $"Wake-ups: {overhead.WakeUps}, {ranks}, max {Micro(overhead.LatenessMaximum)}"
            : $"Wake-ups: {ranks}";
    }

    private static string Processor(int run, IssuingOverhead overhead)
    {
        var share = overhead.RunTime > TimeSpan.Zero ? 100.0 * overhead.IssuingProcessorTime / overhead.RunTime : 0;

        return $"  run {run}: the issuing threads used {Seconds(overhead.IssuingProcessorTime)} s of processor outside their operations and the waits before them " +
            $"over {Seconds(overhead.RunTime)} s of run, {share.ToString("0.00", CultureInfo.InvariantCulture)}% of one processor";
    }

    // Each number of threads in the order it was first measured, with its smallest and its largest round.
    private static IEnumerable<string> Scaling(IReadOnlyList<ScalingPoint> points, bool releaseFigures)
    {
        foreach (var group in points.GroupBy(point => point.Threads))
        {
            if (!releaseFigures)
            {
                yield return $"  {group.Key} threads: {Withheld}";
                continue;
            }

            var smallest = group.MinBy(point => point.ReadsPerSecond);
            var largest = group.MaxBy(point => point.ReadsPerSecond);

            yield return $"  {group.Key} threads: smallest {Reads(smallest.ReadsPerSecond)} in round {smallest.Round}, " +
                $"largest {Reads(largest.ReadsPerSecond)} in round {largest.Round}";
        }
    }

    private static string Bytes(long bytes, bool releaseFigures) =>
        releaseFigures ? bytes.ToString(CultureInfo.InvariantCulture) : Withheld;

    // A time in microseconds with one decimal.
    private static string Micro(TimeSpan time) => (time.Ticks / 10.0).ToString("0.0", CultureInfo.InvariantCulture);

    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture);

    private static string Reads(double readsPerSecond) => readsPerSecond.ToString("0.0", CultureInfo.InvariantCulture);
}
