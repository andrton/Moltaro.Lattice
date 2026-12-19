namespace Moltaro.Lattice.Access;

// What a write expects of the state of its entity, which the master compares with the state it finds: its
// revision, given to a partial update or spelled by a String version, or its Int64 version
// (LatticeEntityType.Version). A missing entity holds neither.
internal readonly record struct ExpectedState(LatticeRevision Revision, long Int64Version, bool IsInt64Version)
{
    public static ExpectedState Of(LatticeRevision revision) => new(revision, 0, false);

    public static ExpectedState OfInt64Version(long version) => new(default, version, true);

    public bool Holds(in RevisionParts state) =>
        IsInt64Version ? state.Int64Version == Int64Version : state.Revision == Revision;
}
