using Moltaro.Lattice.Measurements.Manifests;

namespace Moltaro.Lattice.Measurements.Node;

// The driver of the single-node runs, on the host: it reads the manifest, checks the machine, publishes
// the program for linux-x64, builds the image of the node tagged with the commit and runs each side in a
// container with the manifest's limits, and collects the reports.
internal static class NodeDriver
{
    // Why a run of the kind given cannot start under the manifest, or null when the manifest allows it. A
    // gate run is refused under a manifest that does not state the limits of the container, the
    // thresholds of the check of the machine and the load, or that the owner has not approved; a smoke
    // run under one that does not state the limits.
    public static string? Refusal(RunManifest manifest, NodeRunKindEnum kind) =>
        throw new NotSupportedException("The driver of the single-node runs is not built yet.");
}
