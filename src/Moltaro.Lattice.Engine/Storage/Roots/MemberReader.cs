using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Storage.Roots;

// Reads the key that one member of a collection gives an entry of an index over the members: a part of the member from
// its entry of the collection, every other part from the root. A caller goes through the members by Ordinal, 0 to Count
// less one; a root never changes, so an ordinal names the same member as long as the root lives. Valid as long as a reader
// of its root is. Allocates nothing.
internal ref struct MemberReader : IKeySource
{
    // The bytes a caller gives for a value two chunks hold: the widest value of fixed width.
    public const int ScratchBytes = 16;

    private readonly RootReader _root;

    private readonly CollectionKeys _members;

    private readonly Span<byte> _scratch;

    public MemberReader(RootReader root, MemberPlace members, Span<byte> scratch)
    {
        _root = root;
        _members = root.Entries(members.Collection, members.Entry);
        _scratch = scratch;
        Count = _members.Count;
    }

    // The members of the collection, 0 for one that is absent.
    public int Count { get; }

    // The member whose key is read.
    public int Ordinal { get; set; }

    // Whether the collection of the other root is this one, unchanged, known without a look at its members
    // (CollectionKeys.HasEntriesOf).
    public readonly bool HasMembersOf(in MemberReader other) => _members.HasEntriesOf(other._members);

    public readonly bool IsNull(in StoredField stored) =>
        stored.LiesInEntry ? _members.IsNull(Ordinal, stored) : _root.IsNull(stored);

    public readonly ReadOnlySpan<byte> StoredBytes(in StoredField stored) =>
        stored.LiesInEntry ? _members.Bytes(Ordinal, stored.Offset, stored.Width, _scratch) : _root.StoredBytes(stored);

    public readonly ValueDescriptor ReadDescriptor(in StoredField stored) =>
        stored.LiesInEntry ? _members.Descriptor(Ordinal, stored.Offset, out _) : _root.ReadDescriptor(stored);

    public readonly ReadOnlySpan<byte> TextBytes(in StoredField stored, in ValueDescriptor descriptor) =>
        stored.LiesInEntry ? _members.TextBytes(Ordinal, descriptor) : _root.TextBytes(descriptor);

    public readonly StoredTextReader ReadText(in StoredField stored) =>
        stored.LiesInEntry ? _members.Text(Ordinal, stored.Offset) : _root.ReadText(stored);
}
