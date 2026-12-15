namespace Moltaro.Lattice.Engine.Persistence;

// What one checkpoint did, for the tests of the engine and the measurement program: the base
// position it reached (the one it started from when it moved nothing), the saves it sent, the
// roots they stored and the stored root IDs whose rows they removed.
internal readonly record struct CheckpointResult(ulong Position, int Saves, long Roots, long Removed);
