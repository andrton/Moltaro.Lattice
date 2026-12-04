namespace Moltaro.Lattice.Measurements.Workload;

// The classes of the reads of the reference fixture, each reported as its own line: the first two are
// judged together against the small-read target, the range reads are reported against the same figure,
// and the reads through protected views are a stream of their own, reported with the duration of their
// scope (docs/design/milestone-1-engine-contract.md, "Reproducible first fixture").
internal enum ReadClassEnum
{
    // A read by the primary key, of an entity that exists or of a key that is missing.
    Identifier,

    // A lookup of every entity whose declared index holds the values given, all fields of the index
    // named.
    ExactIndex,

    // A lookup by the leading field of a compound index, or from a lower bound, with a Limit of 20.
    Range,

    // A read by the primary key through a protected view.
    View,
}
