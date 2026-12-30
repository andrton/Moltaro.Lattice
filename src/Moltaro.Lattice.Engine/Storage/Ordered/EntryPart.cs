using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Storage.Ordered;

// One part of the entries of an index, as IndexLayout lays it out: how the root stores the value of the
// field it takes its value from, its width in an entry (0 for a String, whose width is that of its value),
// the bit of the null bitmap of an entry that says it is null (NoNullBit for a part that is never null),
// and for a String the comparison its field declares. FieldPosition is the logical
// position in the index. Every value of a composite reference has that position
// and null bit in common, and its own zero-based KeyPart in the reference.
// For a scalar, including a scalar reference, KeyPart is -1.
//
// Stored is the field, where the root layout places it and how it stores it, its offset, width and null
// bit in a root (Values.StoredField), resolved once with the layout of the index, so that every reader of
// a part of a root reads it with no lookup of its field (IndexLayout, Engine.Indexes.IndexOrder).
internal readonly record struct EntryPart(int Width, int NullBit, int FieldPosition, int KeyPart, TextComparison? Comparison, StoredField Stored)
{
    // The null bit of a part that is never null.
    public const int NoNullBit = -1;

    // The bytes of the widest part that is no String: a Decimal or a Guid.
    public const int WidestFixed = 16;

    // A field rather than a property, so that a reader of a part reads it where it lies in the array of
    // the parts, by reference, without a copy of its 24 bytes (Unsafe.SizeOf) for each part.
    public readonly StoredField Stored = Stored;

    // How the root stores the value of the part: the type of its stored field.
    public StoredTypeEnum Type => Stored.Type;

    // Whether the part is a String, whose width in an entry is that of its value.
    public bool IsText => Type == StoredTypeEnum.String;

    // The part of a value bound to the field, not null, in its stored form, for a part that is no String: written into the
    // scratch given, of WidestFixed bytes.
    public ReadOnlySpan<byte> FixedOf(scoped in IndexValue value, Span<byte> scratch)
    {
        var bytes = scratch[..Width];

        if (KeyPart < 0)
        {
            StoredScalars.WriteBound(bytes, Type, value);
        }
        else
        {
            StoredScalars.WriteKeyPart(bytes, Type, value.Composite.Part(KeyPart));
        }

        return bytes;
    }

    // The text of the part of a value bound to the field, for a String part; null for a null.
    public string? TextOf(in IndexValue value) => KeyPart < 0 ? value.Text : value.Composite.Part(KeyPart).Text;
}
