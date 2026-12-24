namespace Moltaro.Lattice.TestSupport.Versions;

// The key of an entity with the version and the revision of one of its states.
internal readonly record struct KeptState(long Id, object? Version, LatticeRevision Revision);
