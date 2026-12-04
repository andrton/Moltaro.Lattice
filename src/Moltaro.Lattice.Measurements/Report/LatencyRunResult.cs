namespace Moltaro.Lattice.Measurements.Report;

// What one latency run gave: the figures of every class and the overhead of its issuing.
internal sealed record LatencyRunResult(IReadOnlyDictionary<LatencyClassEnum, LatencySummary> Classes, IssuingOverhead Overhead);
