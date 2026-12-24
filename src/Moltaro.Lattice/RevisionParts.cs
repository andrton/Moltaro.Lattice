namespace Moltaro.Lattice;

// What a state of an entity is numbered by: the history of the database, the sequence of the write that made
// it, and its member mark, which says which member of the batch made it and under which leadership
// (MemberMarkOf). Its revision and its Int64 version are made from them (LatticeEntityType.Version).
internal readonly record struct RevisionParts(ulong History, ulong Sequence, uint MemberMark)
{
    // The history with the member mark in its high word, and the sequence. The members of one batch, which share
    // its sequence, differ in the high word, and so do two leaderships that both used a sequence.
    public LatticeRevision Revision => new(History ^ ((ulong)MemberMark << 32), Sequence);

    // The sequence with the low 16 bits of the member mark in its high 16 bits, mixed by the 64-bit finalizer of
    // MurmurHash3, fmix64 of src/MurmurHash3.cpp in github.com/aappleby/smhasher, commit
    // 92cf3702fcfaadc84eb7bef59825a23e0cd84f56, by Austin Appleby, public domain; then multiplied by an odd
    // number made of the history and the high 16 bits of the mark. Both steps are one-to-one, so the version is 0
    // only where the mixed value is, which no sequence below 2^48 gives; the bounds this sets are stated by
    // LatticeEntityType.Version.
    public long Int64Version
    {
        get
        {
            var mixed = Sequence ^ ((ulong)MemberMark << 48);

            mixed ^= mixed >> 33;
            mixed *= 0xff51afd7ed558ccdUL;
            mixed ^= mixed >> 33;
            mixed *= 0xc4ceb9fe1a85ec53UL;
            mixed ^= mixed >> 33;

            return (long)(mixed * (((History ^ (MemberMark >> 16)) << 1) | 1));
        }
    }

    // The state a single write at the position made.
    public static RevisionParts OfWrite(LatticePosition position) =>
        new(position.History, position.Sequence, MemberMarkOf(0, position.Leadership));

    // The state the member at the place given among the members of a batch at the position made.
    public static RevisionParts OfMember(LatticePosition position, int place, int count) =>
        new(position.History, position.Sequence, MemberMarkOf(MemberNumber(place, count), position.Leadership));

    // The mark of the state that the member of the number made under the leadership: the number with the random half
    // of the leadership over it. A master that opens the store after a failover can use the sequence of a lost commit
    // again, and by its mark the state it makes there is told from the lost one. The master that writes a state makes
    // the mark, or the one that recovers it from the journal, and so does the write-back of a version, on a child too
    // (OfWrite, OfMember); every other path carries the four bytes as they are, and no one reads the number back from
    // them.
    public static uint MemberMarkOf(uint member, long leadership) => member ^ (uint)leadership;

    // The number of the member at the place given among the members of a batch: from 1, in the order of the
    // members, for a batch of two or more; 0 for the one member of a batch of one, whose revision is then that of a
    // single write, as its publication is one of a single change.
    public static uint MemberNumber(int place, int count) => count == 1 ? 0 : (uint)place + 1;
}
