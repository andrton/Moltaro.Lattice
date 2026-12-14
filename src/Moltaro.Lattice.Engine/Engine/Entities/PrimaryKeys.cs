using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Entities;

// The primary keys of one entity type: the kind of its key (KeyKindEnum), the hash of a key in the primary
// index under the seed of the instance, when two keys are one key, the key a root stores, and the form of a
// key in the replication stream. Every key type of the catalog is stored; a String key is equal to
// another, and hashed, under the comparison its field declares, by the comparison of the schema
// (ValueComparer). A String key may have Dictionary storage, as any String field may: the root
// then names the entry of its text in the text table, and the comparison reads the text there, as a read
// reads it.
//
// Made once with the table of its entity type (EntityTable.Open) and never changed: it holds a reference
// to the entity type and three scalars, none of which changes, so any thread calls it, a read inside the
// protection of reads as well as the holder of the lock of the writes, and a copy is the same keys. A
// value held by the table in a readonly field (EntityTable.Keys), so that its fields lie in the table and a
// read by key loads them as it loads the table's own, with no second object to reach; its members are
// called on that field where it lies, without a copy. Its users are the index and the reads of the table,
// the keys an enumeration returned (ReturnedKeys, which holds a copy), the order of the writes of one
// entity (Writes.PendingWrite), the conversion of a key a caller gives (Sets.KeyArgument), the loader of a
// child and the encoding of a Delete. An index whose entries name entities, such as one unique by its
// index key and the identity of the entity, takes the hash and the equality of that identity here:
// HashOf, KeysEqual and StoredWords.
internal readonly struct PrimaryKeys
{
    private readonly LatticeEntityType _entityType;

    // Whether an integer key is of an unsigned type, which the root stores as such.
    private readonly bool _unsignedKey;

    // The encoding of the text of the database, in which a root stores the text of a String key.
    private readonly LatticeStringEncodingEnum _stringEncoding;

    // The seed of the hashes of the primary index, the one of the instance (HashOf). Kept here alone,
    // never stored, sent or shown.
    private readonly ulong _seed;

    public PrimaryKeys(LatticeEntityType entityType, LatticeStringEncodingEnum stringEncoding, ulong seed)
    {
        _entityType = entityType;
        KeyKind = entityType.PrimaryKey.Count == 1 ? KeyKindOf(entityType.PrimaryKey[0]) : KeyKindEnum.Composite;
        _unsignedKey = IsUnsigned(entityType.PrimaryKey[0]);
        _stringEncoding = stringEncoding;
        _seed = seed;
    }

    public KeyKindEnum KeyKind { get; }

    // The key field for a scalar lookup.
    public LatticeField Field => _entityType.PrimaryKey[0];

    // A fixed-width key read from the canonical bytes of a checked root, for child application
    // or for checking the root of a forwarded write against the request key.
    public EntityKey ReadFixedKey(ReadOnlySpan<byte> bytes)
    {
        if (KeyKind == KeyKindEnum.Guid)
        {
            return EntityKey.OfGuid(StoredScalars.ReadGuid(bytes));
        }

        Debug.Assert(KeyKind == KeyKindEnum.Integer);
        var integer = _unsignedKey ? unchecked((long)StoredScalars.ReadUnsigned(bytes)) : StoredScalars.ReadInteger(bytes);
        return EntityKey.OfInteger(_entityType.PrimaryKey[0].Declaration.Type, integer);
    }

    // A key of the String key type from its text, hashed under the seed of this instance: for the loader
    // of a child, which reads the text from a root it received before it places it
    // (Child.Loading.ReceivedChanges).
    public EntityKey KeyOfText(string text) => EntityKey.OfText(text, TextHash(text));

    // A lookup key on the wire is the ordered sequence of its declared parts. Each
    // uses the scalar form: eight little-endian bytes of integer bits, a Guid in
    // TryWriteBytes order, or a UInt32 length and that many UTF-8 bytes.
    public long KeyLength(in EntityKey key)
    {
        if (KeyKind != KeyKindEnum.Composite)
        {
            return PartLength(Field.Declaration.Type, key.Text);
        }

        ref readonly var value = ref key.Composite;
        var fields = _entityType.PrimaryKey;
        var length = 0L;
        for (var index = 0; index < fields.Count; index++)
        {
            length = checked(length + PartLength(fields[index].Declaration.Type, value.Part(index).Text));
        }

        return length;
    }

    private static long PartLength(LatticeFieldTypeEnum type, string? text) => type switch
    {
        LatticeFieldTypeEnum.String => (long)sizeof(uint) + Encoding.UTF8.GetByteCount(text!),
        LatticeFieldTypeEnum.Guid => 16,
        _ => sizeof(long),
    };

    // The lookup spelling may have a different encoded size than the stored one.
    // KeyLength and WriteKey both use the supplied text, even for sparse effects.
    public void WriteKey(in EntityKey key, IBufferWriter<byte> output)
    {
        switch (KeyKind)
        {
            case KeyKindEnum.Integer:
                WriteInteger(output, key.Integer);
                return;
            case KeyKindEnum.Guid:
                WriteGuid(output, key.Guid);
                return;
            case KeyKindEnum.Text:
                WriteText(output, key.Text!);
                return;
        }

        ref readonly var value = ref key.Composite;
        var fields = _entityType.PrimaryKey;
        for (var index = 0; index < fields.Count; index++)
        {
            var part = value.Part(index);
            switch (fields[index].Declaration.Type)
            {
                case LatticeFieldTypeEnum.String:
                    WriteText(output, part.Text!);
                    break;
                case LatticeFieldTypeEnum.Guid:
                    WriteGuid(output, part.Get<Guid>());
                    break;
                default:
                    WriteInteger(output, unchecked((long)part.Integer));
                    break;
            }
        }
    }

    private static void WriteInteger(IBufferWriter<byte> output, long bits)
    {
        BinaryPrimitives.WriteInt64LittleEndian(output.GetSpan(sizeof(long)), bits);
        output.Advance(sizeof(long));
    }

    private static void WriteGuid(IBufferWriter<byte> output, Guid guid)
    {
        guid.TryWriteBytes(output.GetSpan(16));
        output.Advance(16);
    }

    private static void WriteText(IBufferWriter<byte> output, string text)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(output.GetSpan(sizeof(uint)), (uint)Encoding.UTF8.GetByteCount(text));
        output.Advance(sizeof(uint));
        Protocol.WriteUtf8(output, text);
    }

    // Only the schema determines where the key ends. The stored text bound applies
    // when the root is checked, not to an equivalent lookup spelling.
    public EntityKey ReadKey(ref SequenceReader<byte> input)
    {
        switch (KeyKind)
        {
            case KeyKindEnum.Integer:
                var type = Field.Declaration.Type;
                return EntityKey.OfInteger(type, unchecked((long)ReadInteger(type, ref input)));
            case KeyKindEnum.Guid:
                return EntityKey.OfGuid(ReadGuid(ref input));
            case KeyKindEnum.Text:
                return KeyOfText(ReadText(ref input));
        }

        var fields = _entityType.PrimaryKey;
        var parts = new LatticeKeyPart[fields.Count];
        for (var index = 0; index < fields.Count; index++)
        {
            var fieldType = fields[index].Declaration.Type;
            parts[index] = fieldType switch
            {
                LatticeFieldTypeEnum.String => ReadText(ref input),
                LatticeFieldTypeEnum.Guid => ReadGuid(ref input),
                _ => LatticeKeyPart.FromInteger(fieldType, ReadInteger(fieldType, ref input)),
            };
        }

        var value = PrimaryKey.FromOwned(parts);
        return EntityKey.OfComposite(value, HashOf(value));
    }

    private Int128 ReadInteger(LatticeFieldTypeEnum type, ref SequenceReader<byte> input)
    {
        if (!input.TryReadLittleEndian(out long integer))
        {
            throw InvalidKey($"{input.Remaining} bytes are fewer than an integer key takes.");
        }

        Int128 value = type == LatticeFieldTypeEnum.UInt64 ? unchecked((ulong)integer) : integer;
        if (!IntegerRange.Of(type).Contains(value))
        {
            throw InvalidKey($"the integer {integer} is not a value of the key type {type}.");
        }

        return value;
    }

    private Guid ReadGuid(ref SequenceReader<byte> input)
    {
        Span<byte> guid = stackalloc byte[16];
        if (!input.TryCopyTo(guid))
        {
            throw InvalidKey($"{input.Remaining} bytes are fewer than a Guid key takes.");
        }

        input.Advance(guid.Length);
        return new Guid(guid);
    }

    private string ReadText(ref SequenceReader<byte> input)
    {
        if (!input.TryReadLittleEndian(out int length) || length < 0 || length > input.Remaining)
        {
            throw InvalidKey("the bytes do not hold the text they announce.");
        }

        string text;
        try
        {
            text = Protocol.StrictUtf8.GetString(input.UnreadSequence.Slice(0, length));
        }
        catch (DecoderFallbackException exception)
        {
            throw InvalidKey($"its text is not well-formed UTF-8 ({exception.Message})");
        }

        input.Advance(length);
        return text;
    }

    // Whether two keys of the entity type are one key, as the schema compares keys: an integer and a
    // Guid by their value, a String by the comparison its field declares (ValueComparer),
    // so that two spellings of a key compared without case are one entity for the order of the writes
    // (Writes.PendingWrite.SharesEntityWith).
    public bool KeysEqual(in EntityKey left, in EntityKey right) => KeyKind switch
    {
        KeyKindEnum.Integer => left.Integer == right.Integer,
        KeyKindEnum.Guid => left.Guid == right.Guid,
        KeyKindEnum.Composite => _entityType.Target.Equals(left.Composite, right.Composite),
        _ => _entityType.PrimaryKey[0].Declaration.TextComparison!.Equals(left.Text, right.Text),
    };

    // A hash match is only a candidate. Compare every field of that same root,
    // with the comparison and signedness of the individual key declaration.
    public bool Matches(in RootReader stored, in PrimaryKey key)
    {
        var fields = _entityType.PrimaryKey;
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            var part = key.Part(index);
            var same = field.Declaration.Type switch
            {
                LatticeFieldTypeEnum.String => ValueComparer.TextEquals(stored.ReadText(field), field.Declaration, part.Text),
                LatticeFieldTypeEnum.Guid => stored.GetGuid(field) == part.Get<Guid>(),
                _ => StoredInteger(stored, field) == unchecked((long)part.Integer),
            };
            if (!same)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUnsigned(LatticeField field) => field.Declaration.Type
        is LatticeFieldTypeEnum.UInt8 or LatticeFieldTypeEnum.UInt16 or LatticeFieldTypeEnum.UInt32 or LatticeFieldTypeEnum.UInt64;

    private static long StoredInteger(in RootReader stored, LatticeField field) =>
        IsUnsigned(field) ? unchecked((long)stored.GetUnsigned(field)) : stored.GetInteger(field);

    // The words of the integer or Guid key a root stores, as a place of the set of a walk holds them
    // (ReturnedKeys): the integer and 0, or the two halves of the Guid.
    public (long First, long Second) StoredWords(in RootReader stored)
    {
        if (KeyKind == KeyKindEnum.Integer)
        {
            return (StoredInteger(stored), 0);
        }

        var guid = stored.GetGuid(_entityType.PrimaryKey[0]);
        ref var halves = ref Unsafe.As<Guid, long>(ref guid);

        return (halves, Unsafe.Add(ref halves, 1));
    }

    // The integer key a root stores, as EntityKey.Integer holds it: read as the unsigned type it is
    // stored as when the key type is unsigned.
    public long StoredInteger(in RootReader stored) =>
        _unsignedKey ? unchecked((long)stored.GetUnsigned(_entityType.PrimaryKey[0])) : stored.GetInteger(_entityType.PrimaryKey[0]);

    // A composite returned key occupies the same chunks as String keys.
    // The schema supplies the order and types. Each text has a length in
    // code units, each integer its full bits, and a Guid all sixteen bytes.
    private const int LengthUnits = sizeof(int) / sizeof(char);
    private const int GuidUnits = 16 / sizeof(char);
    private const int IntegerUnits = sizeof(long) / sizeof(char);

    public PartSizes ReturnedSize(in RootReader stored, int maxArrayLength)
    {
        if (KeyKind != KeyKindEnum.Composite)
        {
            return KeyKind == KeyKindEnum.Text ? new PartSizes(TextBound(stored, Field)) : default;
        }

        var count = new PartSizeCounter(maxArrayLength, ValueBlocks.MostValueBytes + LengthUnits, PartBuffer<char>.Prefix);
        var fields = _entityType.PrimaryKey;
        for (var index = 0; index < fields.Count; index++)
        {
            count.Add(PartBound(stored, fields[index]));
        }

        return count.Size;
    }

    private int PartBound(in RootReader stored, LatticeField field) => field.Declaration.Type switch
    {
        LatticeFieldTypeEnum.String => LengthUnits + TextBound(stored, field),
        LatticeFieldTypeEnum.Guid => GuidUnits,
        _ => IntegerUnits,
    };

    // Under read protection, into room already counted for the entire
    // key. Decode straight into the chunk. A UTF-8 part can finish short
    // of its bound, leaving more room for the next part.
    public int CopyReturned(in RootReader stored, Array chunk, int start)
    {
        var buffer = new PartBuffer<char>(chunk, start);
        var fields = _entityType.PrimaryKey;
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            var room = buffer.Room(PartBound(stored, field));
            switch (field.Declaration.Type)
            {
                case LatticeFieldTypeEnum.String:
                    var length = room.Length == LengthUnits ? 0 : stored.ReadText(field).Read(room[LengthUnits..]);
                    MemoryMarshal.Write(MemoryMarshal.AsBytes(room[..LengthUnits]), in length);
                    buffer.Advance(LengthUnits + length);
                    break;
                case LatticeFieldTypeEnum.Guid:
                    var guid = stored.GetGuid(field);
                    MemoryMarshal.Write(MemoryMarshal.AsBytes(room), in guid);
                    buffer.Advance(room.Length);
                    break;
                default:
                    var bits = StoredInteger(stored, field);
                    MemoryMarshal.Write(MemoryMarshal.AsBytes(room), in bits);
                    buffer.Advance(room.Length);
                    break;
            }
        }

        return buffer.Finish();
    }

    // Hash equality alone never suppresses a result. Read the stored
    // root and the remembered parts under the same schema comparison.
    public bool MatchesReturned(in RootReader stored, Array chunk, int start, int length)
    {
        var segments = chunk as char[][];
        ReadOnlySpan<char> remaining = segments is null
            ? ((char[])chunk).AsSpan(start, length)
            : PartBuffer<char>.Used(segments[0]);
        var segment = 0;
        var fields = _entityType.PrimaryKey;
        for (var index = 0; index < fields.Count; index++)
        {
            if (remaining.IsEmpty)
            {
                remaining = PartBuffer<char>.Used(segments![++segment]);
            }

            var field = fields[index];
            switch (field.Declaration.Type)
            {
                case LatticeFieldTypeEnum.String:
                    var units = MemoryMarshal.Read<int>(MemoryMarshal.AsBytes(remaining[..LengthUnits]));
                    if (!ValueComparer.TextEquals(stored.ReadText(field), field.Declaration, remaining.Slice(LengthUnits, units)))
                    {
                        return false;
                    }

                    remaining = remaining[(LengthUnits + units)..];
                    break;
                case LatticeFieldTypeEnum.Guid:
                    if (stored.GetGuid(field) != MemoryMarshal.Read<Guid>(MemoryMarshal.AsBytes(remaining[..GuidUnits])))
                    {
                        return false;
                    }

                    remaining = remaining[GuidUnits..];
                    break;
                default:
                    if (StoredInteger(stored, field) != MemoryMarshal.Read<long>(MemoryMarshal.AsBytes(remaining[..IntegerUnits])))
                    {
                        return false;
                    }

                    remaining = remaining[IntegerUnits..];
                    break;
            }
        }

        return true;
    }

    // The code units the text of a String key that a root stores takes at most: its bytes in a UTF-8
    // database, where every byte is at most one code unit, and half its bytes in a UTF-16 one; at least
    // 2 for a text that is not empty, the room a read of stored text needs for a surrogate pair
    // (StoredTextReader.Read).
    private int TextBound(in RootReader stored, LatticeField field)
    {
        var bytes = stored.GetLength(field);

        if (bytes == 0)
        {
            return 0;
        }

        return Math.Max(2, _stringEncoding == LatticeStringEncodingEnum.Utf16 ? bytes / 2 : bytes);
    }

    // The hash of a key in the index, under the seed the instance drew when it opened, so that nobody who
    // does not know the seed can choose keys that share a hash and lengthen one chain of the index, and the
    // index depends on nothing a process sets. For a String, the seeded hash of the comparison its field
    // declares (ValueComparer.TextHash), computed with the key. For an integer, held as a long,
    // and for a Guid, all its bits mixed by the finalizer of MurmurHash3 (ValueComparer), the seed mixed in by an
    // exclusive or before the finalizer, into the integer and into the second half of the Guid:
    // Int64.GetHashCode and Guid.GetHashCode are the exclusive or of the halves or the quarters of the value,
    // which keys of a structure share systematically, such as (shard << 32) | id or (i << 32) | i, all of
    // hash 0. Under the seed 0 a key enters the finalizer unchanged. Keys that are one key (KeysEqual) have
    // one hash, so the coordinator of the writes compares the entities of two writes by it before it compares
    // their keys (Writes.PendingWrite.SharesEntityWith).
    public uint HashOf(in EntityKey key)
    {
        if (KeyKind is KeyKindEnum.Text or KeyKindEnum.Composite)
        {
            return key.Hash;
        }

        if (KeyKind == KeyKindEnum.Integer)
        {
            return IntegerHash(key.Integer);
        }

        return ValueComparer.GuidHash(key.Guid, _seed);
    }

    public uint HashOf(in PrimaryKey key) => ValueComparer.KeyHash(_entityType.PrimaryKey, key, _seed);

    // The hash of an integer key in the index, of its 64 bits as EntityKey.Integer holds them (HashOf).
    public uint IntegerHash(long integer) => ValueComparer.IntegerHash(integer, _seed);

    // The hash of a Guid key in the index, of its two halves (HashOf).
    public uint GuidHash(long low, long high) => ValueComparer.GuidHash(low, high, _seed);

    // The hash of a String key in the index, of the text a caller gave (HashOf); for Sets.KeyArgument,
    // which computes it before the read enters the protection of reads.
    public uint TextHash(ReadOnlySpan<char> text) => ValueComparer.TextHash(_entityType.PrimaryKey[0].Declaration, text, _seed);

    // The hash of the key a root stores, as HashOf hashes that key, without allocating: for the keys a
    // search through a secondary index remembers (Entities.WalkProgress), which meets its roots through
    // that index and not through the primary one, so it has no hash of the primary index to take. A String
    // key is read a piece at a time and hashed as its text is (ValueComparer.TextHash). Inside
    // the protection of reads.
    public uint StoredHash(in RootReader stored)
    {
        var field = _entityType.PrimaryKey[0];

        switch (KeyKind)
        {
            case KeyKindEnum.Integer:
                return IntegerHash(StoredInteger(stored));

            case KeyKindEnum.Guid:
                return ValueComparer.GuidHash(stored.GetGuid(field), _seed);

            case KeyKindEnum.Composite:
                var hash = 0U;
                var fields = _entityType.PrimaryKey;
                for (var index = 0; index < fields.Count; index++)
                {
                    var current = fields[index];
                    var next = current.Declaration.Type switch
                    {
                        LatticeFieldTypeEnum.String => ValueComparer.TextHash(current.Declaration, stored.ReadText(current), _seed),
                        LatticeFieldTypeEnum.Guid => ValueComparer.GuidHash(stored.GetGuid(current), _seed),
                        _ => IntegerHash(StoredInteger(stored, current)),
                    };
                    hash = ValueComparer.AppendHash(hash, next, _seed);
                }

                return hash;

            default:
                return ValueComparer.TextHash(field.Declaration, stored.ReadText(field), _seed);
        }
    }

    // The saved form of the key a root stores, by which the saved base of a Durable master keeps one row for
    // each key (Engine.Persistence.Checkpoint): equal for two keys exactly when the schema holds them equal,
    // and never decoded, since the loader reads the key from the image. An integer is its eight bytes of bits,
    // a Guid its sixteen bytes, a text its code units as its comparison maps them (TextComparison.ToUpper
    // without case), two bytes each; all little-endian. In a composite key a text part has its byte count
    // first, a UInt32, so that two keys cannot run into each other. Inside the protection of reads.
    public int SavedKeyLength(in RootReader stored)
    {
        if (KeyKind == KeyKindEnum.Text)
        {
            return checked(2 * TextLength(stored.ReadText(Field)));
        }

        if (KeyKind != KeyKindEnum.Composite)
        {
            return KeyKind == KeyKindEnum.Guid ? 16 : sizeof(long);
        }

        var length = 0;
        foreach (var field in _entityType.PrimaryKey)
        {
            length = checked(length + field.Declaration.Type switch
            {
                LatticeFieldTypeEnum.String => sizeof(uint) + checked(2 * TextLength(stored.ReadText(field))),
                LatticeFieldTypeEnum.Guid => 16,
                _ => sizeof(long),
            });
        }

        return length;
    }

    // Writes the saved form of the key, SavedKeyLength bytes, at the start of the destination.
    public void WriteSavedKey(in RootReader stored, Span<byte> destination)
    {
        if (KeyKind == KeyKindEnum.Composite)
        {
            var written = 0;
            foreach (var field in _entityType.PrimaryKey)
            {
                written += WriteSavedPart(stored, field, destination[written..], prefixed: true);
            }

            return;
        }

        WriteSavedPart(stored, Field, destination, prefixed: false);
    }

    private int WriteSavedPart(in RootReader stored, LatticeField field, Span<byte> destination, bool prefixed)
    {
        switch (field.Declaration.Type)
        {
            case LatticeFieldTypeEnum.String:
                var start = prefixed ? sizeof(uint) : 0;
                var bytes = WriteSavedText(stored.ReadText(field), field.Declaration.TextComparison!.IgnoresCase, destination[start..]);
                if (prefixed)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)bytes);
                }

                return start + bytes;

            case LatticeFieldTypeEnum.Guid:
                stored.GetGuid(field).TryWriteBytes(destination);
                return 16;

            default:
                BinaryPrimitives.WriteInt64LittleEndian(destination, StoredInteger(stored, field));
                return sizeof(long);
        }
    }

    private static int TextLength(StoredTextReader text)
    {
        Span<char> piece = stackalloc char[SavedTextPiece];
        var length = 0;
        int read;
        while ((read = text.Read(piece)) != 0)
        {
            length += read;
        }

        return length;
    }

    private static int WriteSavedText(StoredTextReader text, bool ignoresCase, Span<byte> destination)
    {
        Span<char> piece = stackalloc char[SavedTextPiece];
        Span<char> mapped = stackalloc char[SavedTextPiece];
        var written = 0;
        int read;
        while ((read = text.Read(piece)) != 0)
        {
            var left = piece[..read];
            while (!left.IsEmpty)
            {
                var length = ignoresCase ? TextComparison.ToUpper(left, mapped) : Copy(left, mapped);
                foreach (var unit in mapped[..length])
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(destination[written..], unit);
                    written += sizeof(char);
                }

                left = left[length..];
            }
        }

        return written;

        static int Copy(ReadOnlySpan<char> source, Span<char> target)
        {
            source.CopyTo(target);
            return source.Length;
        }
    }

    // The code units of a text read or mapped at a time while a key is saved.
    private const int SavedTextPiece = 256;

    // The kind of key a key field needs: the schema allows the eight integers, String and Guid.
    private static KeyKindEnum KeyKindOf(LatticeField key) => key.Declaration.Type switch
    {
        LatticeFieldTypeEnum.Int8 or LatticeFieldTypeEnum.UInt8 or LatticeFieldTypeEnum.Int16 or LatticeFieldTypeEnum.UInt16
            or LatticeFieldTypeEnum.Int32 or LatticeFieldTypeEnum.UInt32 or LatticeFieldTypeEnum.Int64 or LatticeFieldTypeEnum.UInt64 => KeyKindEnum.Integer,
        LatticeFieldTypeEnum.Guid => KeyKindEnum.Guid,
        LatticeFieldTypeEnum.String => KeyKindEnum.Text,
        _ => throw new UnreachableException($"The schema declares the key {key.Name} of {key.Declaration.Type}, which no primary key is."),
    };

    private LatticeException InvalidKey(string reason) =>
        new(LatticeErrorEnum.ValidationFailed, $"A key of {_entityType.Name} received from the master is not valid: {reason}");
}
