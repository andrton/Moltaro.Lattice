using System.Globalization;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Entities;

// A primary key in the form the index of its entity type takes it (KeyKindEnum), made by
// Sets.KeyArgument from what a caller gave after it checked it against the key type the schema
// declares. A value, so that a lookup passes it without boxing:
// - an integer key holds its value as the 64 bits of Integer: the value itself for a signed key type,
//   the value zero-extended for UInt8 to UInt32, and the bits of the UInt64 for a UInt64 key, so a
//   key above the largest Int64 is a negative Integer. Within one key type that is one Integer for each
//   value and one value for each Integer, which is all an index needs;
// - a Guid key holds the Guid;
// - a String key holds the text and its hash in the primary index, under the comparison the key field
//   declares and the seed of the instance, computed when the key is made, before the read enters the
//   protection of reads (PrimaryKeys.TextHash);
// - a retained composite key uses the same reference and hash slots for the immutable key in
//   declared types. Direct composite reads borrow the caller's PrimaryKey instead.
// The members of the other kinds are empty.
internal readonly struct EntityKey
{
    private readonly LatticeFieldTypeEnum _type;

    private readonly object? _reference;

    private EntityKey(LatticeFieldTypeEnum type, long integer, Guid guid, object? reference, uint hash)
    {
        _type = type;
        Integer = integer;
        Guid = guid;
        _reference = reference;
        Hash = hash;
    }

    public long Integer { get; }

    public Guid Guid { get; }

    public string? Text => _reference as string;

    public ref readonly PrimaryKey Composite => ref Unsafe.Unbox<PrimaryKey>(_reference!);

    public uint Hash { get; }

    public static EntityKey OfComposite(object normalized, uint hash) => new(LatticeFieldTypeEnum.Reference, 0, default, normalized, hash);

    // An integer key of the key type, given as its 64 bits as Integer says.
    public static EntityKey OfInteger(LatticeFieldTypeEnum type, long bits) => new(type, bits, default, null, 0);

    public static EntityKey OfGuid(Guid guid) => new(LatticeFieldTypeEnum.Guid, 0, guid, null, 0);

    public static EntityKey OfText(string text, uint hash) => new(LatticeFieldTypeEnum.String, 0, default, text, hash);

    // The key for a message, as the caller gave it.
    public override string ToString() => _type switch
    {
        LatticeFieldTypeEnum.Reference => $"composite key of {Composite.Count} fields",
        LatticeFieldTypeEnum.String => Text!,
        LatticeFieldTypeEnum.Guid => Guid.ToString(),
        LatticeFieldTypeEnum.UInt64 => unchecked((ulong)Integer).ToString(CultureInfo.InvariantCulture),
        _ => Integer.ToString(CultureInfo.InvariantCulture),
    };
}
