namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// The entity that has a value and its turn; the default for a value nobody has.
internal readonly record struct SlotOwner(long Id, long Turn)
{
    // What an entity says of the write that left it so: the sequence of the write and the number of the entity in its batch,
    // from which its revision follows.
    public static long TurnOf(long sequence, int place, int count) => (sequence * 1_000) + RevisionParts.MemberNumber(place, count);

    public static LatticeRevision RevisionOf(long turn, LatticePosition ofTheHistory) =>
        new RevisionParts(ofTheHistory.History, (ulong)(turn / 1_000), RevisionParts.MemberMarkOf((uint)(turn % 1_000), ofTheHistory.Leadership)).Revision;

    public override string ToString() => Id == 0 ? "nobody" : $"entity {Id} of write {Turn / 1_000}, member {Turn % 1_000}";
}
