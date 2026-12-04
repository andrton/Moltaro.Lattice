using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Workload;

// The churn trace of the memory gate: bounded and deterministic, it changes every root of the reference
// fixture and ends at a logical state equal to the loaded fixture, so that a footprint taken after load
// and one taken after the churn compare directly and what the churn leaves retained shows as growth.
// Every side of the comparison applies the same steps.
//
// It runs in four passes over the fixture, in the order of its records:
// 1. Away: every root is replaced by a moved form. A Dictionary value moves to another value of its set
//    (Region and Section to the next of their 16, each permission of a role 8 places on among the 64);
//    the indexed text moves to a value no root of the fixture holds, so that a Unique index never sees
//    two equal values (Login, Email, Name of a group, of a role and of a setting); DisplayName grows,
//    IsActive flips, the references and the options move to their neighbours, Value changes the case of
//    its ASCII letters and keeps its length.
// 2. Delete: every root whose identity, or for a setting the number of its key, is a multiple of
//    DeletedEvery is deleted: a fixed share of 10% of every type.
// 3. Recreate: the deleted roots are inserted again with the fixture's values.
// 4. Back: every root that was not deleted is replaced by its fixture record.
internal static class RoundTripChurn
{
    // Every root whose number is a multiple of this is deleted and recreated.
    public const int DeletedEvery = 10;

    // The steps for the fixture whose records are given, for a schema of its full form. The records are
    // enumerated once for each pass, so a sequence that ReferenceFixture.Generate returns is generated
    // again for each and no copy of the fixture is kept.
    public static IEnumerable<ChurnStep> Steps(LatticeSchema schema, IEnumerable<LatticeRecord> fixture) =>
        throw new NotSupportedException("The churn trace is not built yet.");
}
