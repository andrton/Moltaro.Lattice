namespace Moltaro.Lattice.Measurements.Report;

// The classes the early figure of the small-read gate reports, each in a line of its own and never mixed
// (docs/design/performance-requirements.md, "Accepted measurement conditions").
internal enum LatencyClassEnum
{
    // Reads by identifier and exact-index reads, judged together against the 1 ms target.
    JudgedReads,

    // The reads by identifier of the judged reads, on a line of their own beside them; never judged apart.
    IdentifierReads,

    // The exact-index reads of the judged reads, on a line of their own beside them; never judged apart.
    ExactIndexReads,

    // Leading-key and range reads with Limit 20, reported against the same figure.
    RangeReads,

    // Reads through protected views, timed over the duration of their scope.
    ViewReads,

    // Single-root writes, reported apart from the batches; this harness judges them against no target.
    SingleRootWrites,

    // Two-root write batches, reported without a threshold.
    Batches,
}
