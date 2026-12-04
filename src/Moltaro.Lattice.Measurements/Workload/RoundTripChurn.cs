using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Workload;

// The churn trace of the memory gate: bounded and deterministic, it changes every root of the reference
// fixture and ends at a logical state equal to the loaded fixture, so that a footprint taken after load
// and one taken after the churn compare directly and what the churn leaves retained shows as growth.
// Every side of the comparison applies the same changes, each as a single-root write.
//
// It runs in four passes over the fixture, in the order of its records:
// 1. Away: every root is saved in its moved form (Moved). A Dictionary value moves to another value of
//    its set (Region and Section to the next of their 16, each permission of a role 8 places on among
//    the 64); the indexed text moves to a value no root of the fixture holds, so that a Unique index
//    never sees two equal values (Login, Email, Name of a group, of a role and of a setting);
//    DisplayName grows, IsActive flips, the references and the options move to their neighbours, Value
//    changes the case of its ASCII letters and keeps its length.
// 2. Delete: every root whose identity, or for a setting the number of its key, is a multiple of
//    DeletedEvery is deleted: a fixed share of 10% of every type.
// 3. Recreate: the deleted roots are inserted again with the fixture's values.
// 4. Back: every root that was not deleted is saved with its fixture record.
// Away gives the first pass, Return the other three, Changes all four in order.
internal static class RoundTripChurn
{
    // Every root whose number is a multiple of this is deleted and recreated.
    public const int DeletedEvery = 10;

    // The changes of the whole trace for the fixture whose records are given, for a schema of its full
    // form: Away, then Return. The records are enumerated once for each pass, so a sequence that
    // ReferenceFixture.Generate returns is generated again for each and no copy of the fixture is kept.
    public static IEnumerable<RootChange> Changes(LatticeSchema schema, IEnumerable<LatticeRecord> fixture) =>
        throw new NotSupportedException("The churn trace is not built yet.");

    // The first pass: a Save of the moved form of every root.
    public static IEnumerable<RootChange> Away(LatticeSchema schema, IEnumerable<LatticeRecord> fixture) =>
        throw new NotSupportedException("The churn trace is not built yet.");

    // The other three passes, from the state Away leaves: Delete, Recreate and Back.
    public static IEnumerable<RootChange> Return(LatticeSchema schema, IEnumerable<LatticeRecord> fixture) =>
        throw new NotSupportedException("The churn trace is not built yet.");

    // The moved form of a record of the fixture, as Away saves it: a new record with the same key.
    public static LatticeRecord Moved(LatticeRecord record) =>
        throw new NotSupportedException("The churn trace is not built yet.");
}
