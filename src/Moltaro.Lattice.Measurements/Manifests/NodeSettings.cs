using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moltaro.Lattice.Measurements.Machine;

namespace Moltaro.Lattice.Measurements.Manifests;

// What a manifest of single-node runs fixes for the driver, which reads it from there and from nowhere
// else: the virtual machine the containers run in, the limits of the node's container and the settings of
// the garbage collector passed into it as variables of its environment, the thresholds of
// the check of the machine, the load and the runs of the gates, and whether the owner approved the
// manifest.
// - The read mix is offered open-loop at OfferedReadsPerSecond by ReaderThreads threads together, the
//   views at OfferedViewsPerSecond on top of it, and the write trace at WriteCyclesPerSecond cycles by
//   WriteCallers concurrent callers, after WarmUp for Duration, LatencyRuns times.
// - The memory of every side is measured MemoryRuns times; the scaling of reads is measured closed-loop
//   at each of ScalingThreads, ScalingRounds times in rotation, each for ScalingDuration after
//   ScalingWarmUp.
internal sealed record NodeSettings(
    string Virtualization,
    ContainerLimits Limits,
    IReadOnlyDictionary<string, string> GcSettings,
    MachineThresholds Thresholds,
    int OfferedReadsPerSecond,
    int ReaderThreads,
    int OfferedViewsPerSecond,
    int WriteCyclesPerSecond,
    int WriteCallers,
    TimeSpan WarmUp,
    TimeSpan Duration,
    int LatencyRuns,
    int MemoryRuns,
    IReadOnlyList<int> ScalingThreads,
    TimeSpan ScalingWarmUp,
    TimeSpan ScalingDuration,
    int ScalingRounds,
    bool Approved)
{
    // The settings the manifest states, or null with the reason when it does not state them all.
    public static NodeSettings? Read(RunManifest manifest, out string? missing)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var json = Parse(manifest, out missing);
        var limits = json is null ? null : LimitsOf(json, out missing);

        if (json is null || limits is null)
        {
            return null;
        }

        var check = json["MachineCheck"] as JsonObject;
        var load = json["Load"] as JsonObject;
        var runs = json["Runs"] as JsonObject;
        var gc = json["GcSettings"] as JsonObject;
        var virtualization = Text(json, "Virtualization");

        missing = (check, load, runs, gc, virtualization) switch
        {
            (null, _, _, _, _) => "the thresholds of the check of the machine, MachineCheck",
            (_, null, _, _, _) => "the load, Load",
            (_, _, null, _, _) => "the runs, Runs",
            (_, _, _, null, _) => "the settings of the garbage collector, GcSettings",
            (_, _, _, _, null) => "the virtual machine, Virtualization",
            _ => null,
        };

        if (missing is not null)
        {
            return null;
        }

        var margin = Number<long>(check!, "MemoryMarginBytes", ref missing);
        var window = Number<double>(check!, "QuietWindowSeconds", ref missing);
        var interval = Number<double>(check!, "SampleIntervalMilliseconds", ref missing);
        var utilization = Number<double>(check!, "MostProcessorUtilization", ref missing);
        var reads = Number<int>(load!, "OfferedReadsPerSecond", ref missing);
        var readers = Number<int>(load!, "ReaderThreads", ref missing);
        var views = Number<int>(load!, "OfferedViewsPerSecond", ref missing);
        var cycles = Number<int>(load!, "WriteCyclesPerSecond", ref missing);
        var callers = Number<int>(load!, "WriteCallers", ref missing);
        var warmUp = Number<double>(load!, "WarmUpSeconds", ref missing);
        var duration = Number<double>(load!, "DurationSeconds", ref missing);
        var latencyRuns = Number<int>(runs!, "LatencyRuns", ref missing);
        var memoryRuns = Number<int>(runs!, "MemoryRuns", ref missing);
        var scalingWarmUp = Number<double>(load!, "ScalingWarmUpSeconds", ref missing);
        var scalingDuration = Number<double>(load!, "ScalingSeconds", ref missing);
        var scalingRounds = Number<int>(runs!, "ScalingRounds", ref missing);
        var scaling = (load!["ScalingThreads"] as JsonArray)?.Select(threads => threads?.GetValue<int>() ?? 0).ToList();

        if (scaling is null || scaling.Count == 0 || scaling.Any(threads => threads <= 0))
        {
            missing ??= "the threads of the scaling, Load.ScalingThreads";
        }

        if (missing is not null)
        {
            return null;
        }

        var gcSettings = gc!.ToDictionary(pair => pair.Key, pair => pair.Value?.GetValue<string>() ?? "", StringComparer.Ordinal);

        return new NodeSettings(
            virtualization!,
            limits,
            gcSettings,
            new MachineThresholds(margin, TimeSpan.FromSeconds(window), TimeSpan.FromMilliseconds(interval), utilization),
            reads,
            readers,
            views,
            cycles,
            callers,
            TimeSpan.FromSeconds(warmUp),
            TimeSpan.FromSeconds(duration),
            latencyRuns,
            memoryRuns,
            scaling!,
            TimeSpan.FromSeconds(scalingWarmUp),
            TimeSpan.FromSeconds(scalingDuration),
            scalingRounds,
            Text(json, "Approved") is not null);
    }

    // The limits of the node's container the manifest states, or null with the reason when it does not
    // state them both.
    public static ContainerLimits? ReadLimits(RunManifest manifest, out string? missing)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var json = Parse(manifest, out missing);

        return json is null ? null : LimitsOf(json, out missing);
    }

    private static JsonObject? Parse(RunManifest manifest, out string? missing)
    {
        try
        {
            var json = JsonNode.Parse(manifest.Text) as JsonObject;
            missing = json is null ? "a manifest that is a JSON object" : null;

            return json;
        }
        catch (JsonException exception)
        {
            missing = $"a manifest that parses as JSON: {exception.Message}";

            return null;
        }
    }

    private static ContainerLimits? LimitsOf(JsonObject json, out string? missing)
    {
        missing = null;

        if (json["Node"] is not JsonObject node)
        {
            missing = "the limits of the node's container, Node";

            return null;
        }

        var cpus = Number<double>(node, "Cpus", ref missing);
        var memory = Number<long>(node, "MemoryBytes", ref missing);

        return missing is null ? new ContainerLimits(cpus, memory) : null;
    }

    // A positive number of the section, or zero with the reason when the section does not state one.
    private static T Number<T>(JsonObject section, string name, ref string? missing)
        where T : struct, INumber<T>
    {
        if (section[name] is JsonValue value && value.TryGetValue<T>(out var number) && number > T.Zero)
        {
            return number;
        }

        missing ??= $"a positive number {name}";

        return T.Zero;
    }

    // A text of the manifest, or null when it states none.
    private static string? Text(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
