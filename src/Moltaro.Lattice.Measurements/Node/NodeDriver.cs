using Moltaro.Lattice.Measurements.Manifests;
using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Measurements.Node;

// The driver of the single-node runs, on the host: it reads the manifest, checks the machine, publishes
// the program for linux-x64, builds the image of the node tagged with the commit and runs each side in a
// container with the manifest's limits, and collects the reports. It issues no read and no write itself.
internal static class NodeDriver
{
    // Why a run of the kind given cannot start under the manifest, or null when the manifest allows it. A
    // gate run is refused under a manifest that does not state every setting of NodeSettings, the virtual
    // machine, the limits of the container, the thresholds of the check of the machine and the load among
    // them, or that the owner has not approved; a smoke run under one that does not state the limits.
    public static string? Refusal(RunManifest manifest, NodeRunKindEnum kind) =>
        throw new NotSupportedException("The driver of the single-node runs is not built yet.");

    // The arguments of docker that run one node of the image given with the manifest's limits: --cpus,
    // --memory and --memory-swap from the limits, the settings of the garbage collector as variables of the
    // environment,
    // the folder given mounted for the report, the label of this run, then the image and the arguments of
    // the program inside it.
    public static IReadOnlyList<string> RunArguments(NodeSettings settings, string image, string reportFolder,
        IReadOnlyList<string> programArguments) =>
        throw new NotSupportedException("The driver of the single-node runs is not built yet.");

    // The report of the runs of the kind given. Figures are printed only for a gate run whose figures
    // were released; a smoke run never prints one.
    public static IReadOnlyList<string> Report(GateResults results, NodeRunKindEnum kind, bool releaseFigures) =>
        throw new NotSupportedException("The driver of the single-node runs is not built yet.");
}
