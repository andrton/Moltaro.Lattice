using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Measurements.Node.Reports;

// The report of the scaling run: the total reads a second at every number of threads of every round, in
// the order they were measured.
internal sealed record ScalingReport(IReadOnlyList<ScalingPoint> Points);
