using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Storage.Roots;

// Where the parts of an index key are read from: a root (RootReader), or a root and one member of a collection of it
// (MemberReader). A place is one the layout of the index resolved
// (Ordered.EntryPart.Stored). The loops over the parts take it as a type parameter, so that each source has code of its own
// and no call is virtual.
internal interface IKeySource
{
    bool IsNull(in StoredField stored);

    // The stored bytes of a part of fixed width that is not null, valid until the next call of this source.
    ReadOnlySpan<byte> StoredBytes(in StoredField stored);

    // The descriptor of a text that is not null.
    ValueDescriptor ReadDescriptor(in StoredField stored);

    // The bytes of the text of that descriptor, which does not lie in chunks.
    ReadOnlySpan<byte> TextBytes(in StoredField stored, in ValueDescriptor descriptor);

    StoredTextReader ReadText(in StoredField stored);
}
