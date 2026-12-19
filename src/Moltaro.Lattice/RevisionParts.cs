namespace Moltaro.Lattice;

// What a state of an entity is numbered by: the history of the database, the sequence of the write that made
// it, and the number of the batch member that made it, 0 for a single write. Its revision and its Int64
// version are made from them (LatticeEntityType.Version).
internal readonly record struct RevisionParts(ulong History, ulong Sequence, uint Member)
{
    // The history with the number of the member in its high word, and the sequence. A single write has the
    // member 0, so its revision is the history and the sequence as they are; the members of one batch, which
    // share its sequence, differ in the high word.
    public LatticeRevision Revision => new(History ^ ((ulong)Member << 32), Sequence);

    // The sequence with the number of the member in its high 16 bits, mixed by the 64-bit finalizer of
    // MurmurHash3, fmix64 of src/MurmurHash3.cpp in github.com/aappleby/smhasher, commit
    // 92cf3702fcfaadc84eb7bef59825a23e0cd84f56, by Austin Appleby, public domain; then multiplied by an odd
    // number made of the history. Both steps are one-to-one, so the version is 0 only where the mixed value
    // is, which no sequence below 2^48 gives; the bounds this sets are stated by LatticeEntityType.Version.
    public long Int64Version
    {
        get
        {
            var mixed = Sequence ^ ((ulong)Member << 48);

            mixed ^= mixed >> 33;
            mixed *= 0xff51afd7ed558ccdUL;
            mixed ^= mixed >> 33;
            mixed *= 0xc4ceb9fe1a85ec53UL;
            mixed ^= mixed >> 33;

            return (long)(mixed * ((History << 1) | 1));
        }
    }

    // The state a single write at the position made.
    public static RevisionParts OfWrite(LatticePosition position) => new(position.History, position.Sequence, 0);

    // The state the member at the place given among the members of a batch at the position made.
    public static RevisionParts OfMember(LatticePosition position, int place, int count) =>
        new(position.History, position.Sequence, MemberNumber(place, count));

    // The number of the member at the place given among the members of a batch, which its change stores in the
    // root entry with its stamp: from 1, in the order of the members, for a batch of two or more, so that a
    // read can tell a member of a publication of several changes by a number other than 0; 0 for the one
    // member of a batch of one, whose revision is then that of a single write, as its publication is one of a
    // single change.
    public static uint MemberNumber(int place, int count) => count == 1 ? 0 : (uint)place + 1;
}
