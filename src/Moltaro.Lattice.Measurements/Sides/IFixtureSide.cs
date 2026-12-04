using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Measurements.Sides;

// One side of the memory comparison holding the reference fixture: the engine, or a variant of the
// optimized managed reference. The harness reads and changes every side through the same requests, so
// that the sides can be shown to hold identical states and to give the same answers.
internal interface IFixtureSide
{
    // The name of the side in a report.
    string Name { get; }

    // The answer to the read given, as an application would read it: owned values.
    ReadAnswer Read(ReadRequest request);

    // Makes the changes given as one write: a single-root write for one change, one atomic write batch for
    // several. It completes when the write is applied, and fails when the side refuses it.
    ValueTask WriteAsync(IReadOnlyList<RootChange> changes, CancellationToken cancellationToken);

    // Every entity the side holds, as records: the entity types in the order of the schema, each by its
    // primary key in ascending ordinal order, which is the order the fixture generates them in, so that
    // ReferenceFixture.Digest of them equals the fixture's digest when the side holds the fixture.
    IEnumerable<LatticeRecord> Records();
}
