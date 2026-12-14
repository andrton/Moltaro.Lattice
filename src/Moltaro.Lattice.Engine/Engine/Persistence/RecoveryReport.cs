namespace Moltaro.Lattice.Engine.Persistence;

// What the open of a Durable master loaded, for the tests of the engine and the measurement
// program: the roots of the saved base and the bytes of their images, the journal entries after
// its position, and the changes of those entries applied and skipped because the base already
// held them.
internal readonly record struct RecoveryReport(
    long BaseRoots, long BaseBytes, long Entries, long AppliedChanges, long SkippedChanges);
