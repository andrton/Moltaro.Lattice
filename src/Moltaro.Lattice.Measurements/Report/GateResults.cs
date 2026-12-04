using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Machine;

namespace Moltaro.Lattice.Measurements.Report;

// What the runs of one invocation of the driver produced, for the report: the manifest, by its name and
// its whole text, the image they ran under and what the driver observed of the host and its Docker
// engine (HostReadings.DescribeAsync); the verdict of the check of the machine before each
// container, when there was one; what each node observed of its conditions; the footprint of every side
// and phase of every run; every latency run of the early figure of the small-read gate; and every point
// of the scaling of reads with threads.
internal sealed record GateResults(
    string Manifest,
    string ManifestText,
    string Image,
    string Host,
    IReadOnlyList<MachineVerdict> MachineChecks,
    IReadOnlyList<ObservedConditions> Observed,
    IReadOnlyList<SideFootprint> Footprints,
    IReadOnlyList<LatencyRunResult> LatencyRuns,
    IReadOnlyList<ScalingPoint> Scaling);
