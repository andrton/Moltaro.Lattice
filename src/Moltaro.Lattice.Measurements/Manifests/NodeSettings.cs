using Moltaro.Lattice.Measurements.Machine;

namespace Moltaro.Lattice.Measurements.Manifests;

// What a manifest of single-node runs fixes for the driver, which reads it from there and from nowhere
// else: the limits of the node's container, the thresholds of the check of the machine, the load of the
// early figure of the small-read gate, and whether the owner approved the manifest.
internal sealed record NodeSettings(
    ContainerLimits Limits,
    MachineThresholds Thresholds,
    int OfferedReadsPerSecond,
    int OfferedViewsPerSecond,
    int WriteCallers,
    TimeSpan WarmUp,
    TimeSpan Duration,
    IReadOnlyList<int> ScalingThreads,
    bool Approved)
{
    // The settings the manifest states, or null with the reason when it does not state them all.
    public static NodeSettings? Read(RunManifest manifest, out string? missing) =>
        throw new NotSupportedException("The settings of a single-node manifest are not read yet.");
}
