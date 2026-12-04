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
//   at each of ScalingThreads.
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
    bool Approved)
{
    // The settings the manifest states, or null with the reason when it does not state them all.
    public static NodeSettings? Read(RunManifest manifest, out string? missing) =>
        throw new NotSupportedException("The settings of a single-node manifest are not read yet.");
}
