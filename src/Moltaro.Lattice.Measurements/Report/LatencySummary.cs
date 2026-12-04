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
    TimeSpan Maximum)
{
    // The operations the database took on: every offered one it did not refuse. One MemoryOnly node
    // refuses an operation only when the operation is made, and has no queue that drops one later, so an
    // operation it did not refuse was admitted, whether it completed or ended uncertain.
    public long Admitted => Offered - Refused;
}
