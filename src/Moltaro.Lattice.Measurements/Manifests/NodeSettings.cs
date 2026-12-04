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
// - The node's image holds the program published for RuntimeIdentifier and is built on BaseImage, whose
//   Id has to be BaseId for a gate run. A container that
//   does not end within the time its run is set to take and LoadAllowance is ended. A memory run settles
//   the heap with at most MostSettleCollections collections.
// - The read mix is offered open-loop at OfferedReadsPerSecond by ReaderThreads threads together, the
//   views at OfferedViewsPerSecond on top of it, and the write trace at WriteCyclesPerSecond cycles by
//   WriteCallers concurrent callers, after WarmUp for Duration, LatencyRuns times.
// - The memory of every side is measured MemoryRuns times; the scaling of reads is measured closed-loop
//   at each of ScalingThreads, ScalingRounds times in rotation, each for ScalingDuration after
//   ScalingWarmUp.
internal sealed record NodeSettings(
    string Virtualization,
    string BaseImage,
    string BaseId,
    string RuntimeIdentifier,
    TimeSpan LoadAllowance,
    int MostSettleCollections,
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
        var image = json["Image"] as JsonObject;
        var virtualization = Text(json, "Virtualization");

        missing = (check, load, runs, gc, image, virtualization) switch
        {
            (null, _, _, _, _, _) => "the thresholds of the check of the machine, MachineCheck",
            (_, null, _, _, _, _) => "the load, Load",
            (_, _, null, _, _, _) => "the runs, Runs",
            (_, _, _, null, _, _) => "the settings of the garbage collector, GcSettings",
            (_, _, _, _, null, _) => "the image, Image",
            (_, _, _, _, _, null) => "the virtual machine, Virtualization",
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
        var loadAllowance = Number<double>(runs!, "LoadAllowanceSeconds", ref missing);
        var mostCollections = Number<int>(runs!, "MostSettleCollections", ref missing);
        var baseImage = Text(image!, "Base");
        var baseId = Text(image!, "BaseId");
        var runtimeIdentifier = Text(image!, "RuntimeIdentifier");
        var scaling = Positives(load!["ScalingThreads"]);
        var gcSettings = Texts(gc!);

        if (baseImage is null || baseId is null)
        {
            missing ??= "the base image and its Id, Image.Base and Image.BaseId";
        }

        if (runtimeIdentifier is null)
        {
            missing ??= "the runtime identifier the program is published for, Image.RuntimeIdentifier";
        }

        if (scaling is null)
        {
            missing ??= "the threads of the scaling as positive whole numbers, Load.ScalingThreads";
        }

        if (gcSettings is null)
        {
            missing ??= "the settings of the garbage collector as texts, GcSettings";
        }

        // A window no longer than one interval holds no sample, and a utilization of 1 or more admits
        // any processor: either would let the check admit a machine it did not see quiet.
        if (missing is null && interval >= window * 1_000)
        {
            missing = "a sample interval shorter than the quiet window, MachineCheck.SampleIntervalMilliseconds";
        }

        if (missing is null && utilization >= 1)
        {
            missing = "a utilization limit under 1, MachineCheck.MostProcessorUtilization";
        }

        // Settling needs two readings to compare, so a bound under two could never settle.
        if (missing is null && mostCollections < 2)
        {
            missing = "a bound of at least two collections to settle the heap, Runs.MostSettleCollections";
        }

        if (missing is not null)
        {
            return null;
        }

        return new NodeSettings(
            virtualization!,
            baseImage!,
            baseId!,
            runtimeIdentifier!,
            TimeSpan.FromSeconds(loadAllowance),
            mostCollections,
            limits,
            gcSettings!,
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

    // The positive whole numbers of an array, or null when the node is not an array of them.
    private static List<int>? Positives(JsonNode? node)
    {
        if (node is not JsonArray array || array.Count == 0)
        {
            return null;
        }

        var numbers = new List<int>(array.Count);

        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<int>(out var number) || number <= 0)
            {
                return null;
            }

            numbers.Add(number);
        }

        return numbers;
    }

    // The texts of a section by name, or null when one of its values is not a text.
    private static Dictionary<string, string>? Texts(JsonObject section)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (name, node) in section)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
            {
                return null;
            }

            texts[name] = text;
        }

        return texts;
    }

    // A text of the manifest, or null when it states none.
    private static string? Text(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
