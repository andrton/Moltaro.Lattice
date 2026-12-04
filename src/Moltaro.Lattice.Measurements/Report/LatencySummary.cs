namespace Moltaro.Lattice.Measurements.Report;

// The figures of one class: how many operations were offered and how each ended, and the percentiles and
// the maximum of the latency of every operation that ended, whatever its outcome.
internal sealed record LatencySummary(
    long Offered,
    long Completed,
    long Refused,
    long Uncertain,
    TimeSpan P50,
    TimeSpan P95,
    TimeSpan P99,
    TimeSpan Maximum);
