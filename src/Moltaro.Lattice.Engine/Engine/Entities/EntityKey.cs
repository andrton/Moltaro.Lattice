using System.Globalization;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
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
//   declared types, or the supplied fitting widths on a single delete. Direct
//   composite reads borrow the caller's PrimaryKey instead.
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

    public static EntityKey OfComposite(object value, uint hash) => new(LatticeFieldTypeEnum.Reference, 0, default, value, hash);

    // An integer key of the key type, given as its 64 bits as Integer says.
    public static EntityKey OfInteger(LatticeFieldTypeEnum type, long bits) => new(type, bits, default, null, 0);

    public static EntityKey OfGuid(Guid guid) => new(LatticeFieldTypeEnum.Guid, 0, guid, null, 0);

    public static EntityKey OfText(string text, uint hash) => new(LatticeFieldTypeEnum.String, 0, default, text, hash);

    public long CompositeBytes() => BatchInputCharge.CompositeBytes(_reference);

    // A single delete borrows the caller's key. Its fixed box fits in the
    // ordinary estimate, including when a delete uses the standing reserve.
    // A whole save already holds its strings among the values, except that
    // KeepStoredKey can replace case-insensitive fields with stored spelling.
    public long LocalBytes(WriteKindEnum kind, LatticeEntityType entityType)
    {
        if (_type != LatticeFieldTypeEnum.Reference || kind == WriteKindEnum.Delete)
        {
            return 0;
        }

        if (kind == WriteKindEnum.Update)
        {
            return CompositeBytes();
        }

        var bytes = BatchInputCharge.CompositeStorageBytes(Composite);
        if (kind is WriteKindEnum.Replace or WriteKindEnum.Upsert)
        {
            var fields = entityType.PrimaryKey;
            for (var index = 0; index < fields.Count; index++)
            {
                if (fields[index].Declaration.TextComparison is { IgnoresCase: true })
                {
                    bytes = checked(bytes + BatchInputCharge.TextBytes(Composite.Part(index).Text!));
                }
            }
        }

        return bytes;
    }

    public long ReferencedBytes => Text is { } text ? BatchInputCharge.TextBytes(text) : CompositeBytes();

    // A child retains an additional box only for a single fixed scalar.
    // The integer box occupies the same aligned size for all eight widths.
    public long AttemptBytes => _type switch
    {
        LatticeFieldTypeEnum.String or LatticeFieldTypeEnum.Reference => ReferencedBytes,
        LatticeFieldTypeEnum.Guid => BatchInputCharge.BoxBytes<Guid>(),
        _ => BatchInputCharge.BoxBytes<long>(),
    };

    // A write that can claim a unique value keeps its original spelling and
    // declared widths, even when a replacement reuses the stored key in the root.
    public object AttemptedKey() => _type switch
    {
        LatticeFieldTypeEnum.Int8 => (sbyte)Integer,
        LatticeFieldTypeEnum.UInt8 => (byte)Integer,
        LatticeFieldTypeEnum.Int16 => (short)Integer,
        LatticeFieldTypeEnum.UInt16 => (ushort)Integer,
        LatticeFieldTypeEnum.Int32 => (int)Integer,
        LatticeFieldTypeEnum.UInt32 => (uint)Integer,
        LatticeFieldTypeEnum.Int64 => Integer,
        LatticeFieldTypeEnum.UInt64 => unchecked((ulong)Integer),
        LatticeFieldTypeEnum.Guid => Guid,
        _ => _reference!,
    };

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
