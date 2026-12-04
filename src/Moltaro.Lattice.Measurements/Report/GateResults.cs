using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Machine;

namespace Moltaro.Lattice.Measurements.Report;

// What the runs of one invocation of the driver produced, for the report: the manifest and the image they
// ran under, the verdict of the check of the machine when there was one, the footprint of every side and
// phase of every run, the latencies of the early figure of the small-read gate by class, and the scaling
// of reads with threads.
internal sealed record GateResults(
    string Manifest,
    string Image,
    MachineVerdict? Machine,
    IReadOnlyList<SideFootprint> Footprints,
    IReadOnlyDictionary<LatencyClassEnum, LatencySummary> Latencies,
    IReadOnlyList<ScalingPoint> Scaling);
