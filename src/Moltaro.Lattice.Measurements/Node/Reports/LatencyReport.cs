using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Measurements.Node.Reports;

// The report of one latency run of the engine: the figures of every class.
internal sealed record LatencyReport(IReadOnlyDictionary<LatencyClassEnum, LatencySummary> Classes);
