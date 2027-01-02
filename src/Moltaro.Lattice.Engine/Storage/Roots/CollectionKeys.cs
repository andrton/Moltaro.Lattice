using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Storage.Roots;

// Protected access to collection entries, to the first member of each for a lookup and to any place of one
// for the key of an index over them (MemberReader).
// Packed records may cross a byte chunk. EntryParts keeps both slices, and key comparison
// uses scratch only for a split key. A record with descriptors lies whole in a block and
// its inline locations are relative to that block. See docs/design/arena-protocol.md.
internal readonly ref struct CollectionKeys : ICollectionKeySource
{
    private readonly Arena _arena;

    private readonly StructureLayout _entry;

    private readonly ValueDescriptor _entries;

    private readonly ReadOnlySpan<byte> _payload;

    private readonly LatticeStringEncodingEnum _encoding;

    public CollectionKeys(Arena arena, StructureLayout entry, scoped in ValueDescriptor descriptor, ReadOnlySpan<byte> payload, LatticeStringEncodingEnum encoding)
        : this(arena, entry, descriptor, payload, encoding, CollectionLookup.OpenPayload(arena, descriptor))
    {
    }

    public CollectionKeys(Arena arena, StructureLayout entry, scoped in ValueDescriptor descriptor, ReadOnlySpan<byte> payload,
        LatticeStringEncodingEnum encoding, ReadOnlySpan<byte> lookupPayload)
    {
        _arena = arena;
        _entry = entry;
        _encoding = encoding;
        if (descriptor.Kind == DescriptorKindEnum.Lookup)
        {
            _payload = lookupPayload;
            _entries = ResidentDescriptor.ReadAligned(lookupPayload);
        }
        else
        {
            _payload = payload;
            _entries = descriptor;
        }
    }

    public int Count => _entry.StoredEntryCount(_entries);

    public int Width => Key.Type == StoredTypeEnum.String ? 0 : Key.Width;

    private ref readonly StoredField Key => ref _entry.Place(0);

    private LatticeValueDeclaration Declaration => _entry.DeclarationOf(0);

    // CollectionLookup specializes these operations only for validated
    // PrimaryKey and IndexValue probes. Encode one fixed scalar once for
    // the whole search. A composite never needs scratch wider than one part.
    public void Encode<TProbe>(in TProbe key, Span<byte> destination)
        where TProbe : struct
    {
        if (typeof(TProbe) == typeof(PrimaryKey))
        {
            return;
        }

        ref readonly var probe = ref Unsafe.As<TProbe, IndexValue>(ref Unsafe.AsRef(in key));
        if (!probe.IsNull && Key.Type != StoredTypeEnum.String)
        {
            StoredScalars.WriteBound(destination, Key.Type, probe);
        }
    }

    public uint Hash<TProbe>(in TProbe key, ReadOnlySpan<byte> fixedProbe)
        where TProbe : struct
    {
        var seed = _arena.HashSeed;
        if (typeof(TProbe) == typeof(PrimaryKey))
        {
            ref readonly var composite = ref Unsafe.As<TProbe, PrimaryKey>(ref Unsafe.AsRef(in key));
            return ValueComparer.KeyHash(Declaration.Target!.PrimaryKey, composite, seed);
        }

        ref readonly var probe = ref Unsafe.As<TProbe, IndexValue>(ref Unsafe.AsRef(in key));
        if (probe.IsNull)
        {
            return NullHash(seed);
        }

        return Key.Type == StoredTypeEnum.String
            ? ValueComparer.TextHash(Declaration, probe.Text.AsSpan(), seed)
            : ValueComparer.FixedHash(Key.Type, fixedProbe, seed);
    }

    public uint Hash(int ordinal)
    {
        var seed = _arena.HashSeed;
        if (IsNull(ordinal))
        {
            return NullHash(seed);
        }

        Span<byte> scratch = stackalloc byte[16];
        if (Key.Type == StoredTypeEnum.CompositeReference)
        {
            var hash = 0U;
            foreach (ref readonly var field in _entry.ReferenceParts(0))
            {
                var next = field.Type == StoredTypeEnum.String
                    ? ValueComparer.TextHash(field.Field.Declaration, Text(ordinal, field.Offset), seed)
                    : ValueComparer.FixedHash(field.Type, Bytes(ordinal, field.Offset, field.Width, scratch), seed);
                hash = ValueComparer.AppendHash(hash, next, seed);
            }

            return hash;
        }

        return Key.Type == StoredTypeEnum.String
            ? ValueComparer.TextHash(Declaration, Text(ordinal, Key.Offset), seed)
            : ValueComparer.FixedHash(Key.Type, Bytes(ordinal, Key.Offset, Key.Width, scratch), seed);
    }

    public bool Equal(int left, int right)
    {
        var leftNull = IsNull(left);
        var rightNull = IsNull(right);
        if (leftNull || rightNull)
        {
            return leftNull == rightNull;
        }

        if (Key.Type == StoredTypeEnum.String)
        {
            return ValueComparer.CompareText(Text(left, Key.Offset), Text(right, Key.Offset), Declaration.TextComparison!) == 0;
        }

        Span<byte> leftScratch = stackalloc byte[16];
        Span<byte> rightScratch = stackalloc byte[16];
        foreach (ref readonly var field in _entry.MemberParts)
        {
            var order = field.Type == StoredTypeEnum.String
                ? ValueComparer.CompareText(Text(left, field.Offset), Text(right, field.Offset), field.Field.Declaration.TextComparison!)
                : ValueComparer.CompareStored(field.Type, Bytes(left, field.Offset, field.Width, leftScratch),
                    Bytes(right, field.Offset, field.Width, rightScratch));
            if (order != 0)
            {
                return false;
            }
        }

        return true;
    }

    public bool Equal<TProbe>(int ordinal, in TProbe key, ReadOnlySpan<byte> fixedProbe)
        where TProbe : struct
    {
        var isNull = IsNull(ordinal);
        if (typeof(TProbe) == typeof(PrimaryKey))
        {
            return !isNull && EqualReference(ordinal, Unsafe.As<TProbe, PrimaryKey>(ref Unsafe.AsRef(in key)));
        }

        ref readonly var probe = ref Unsafe.As<TProbe, IndexValue>(ref Unsafe.AsRef(in key));
        if (isNull || probe.IsNull)
        {
            return isNull == probe.IsNull;
        }

        if (Key.Type == StoredTypeEnum.String)
        {
            return ValueComparer.TextEquals(Text(ordinal, Key.Offset), Declaration, probe.Text.AsSpan());
        }

        Span<byte> scratch = stackalloc byte[16];
        return ValueComparer.CompareStored(Key.Type, Bytes(ordinal, Key.Offset, Key.Width, scratch), fixedProbe) == 0;
    }

    private bool EqualReference(int ordinal, in PrimaryKey key)
    {
        Span<byte> scratch = stackalloc byte[16];
        Span<byte> expected = stackalloc byte[16];
        var fields = _entry.ReferenceParts(0);
        for (var index = 0; index < fields.Length; index++)
        {
            ref readonly var field = ref fields[index];
            var part = key.Part(index);
            if (field.Type == StoredTypeEnum.String)
            {
                if (!ValueComparer.TextEquals(Text(ordinal, field.Offset), field.Field.Declaration, part.Text))
                {
                    return false;
                }

                continue;
            }

            var bytes = expected[..field.Width];
            StoredScalars.WriteKeyPart(bytes, field.Type, part);
            if (!Bytes(ordinal, field.Offset, field.Width, scratch).SequenceEqual(bytes))
            {
                return false;
            }
        }

        return true;
    }

    // The spelling of a key that the lookup found by the schema comparison.
    public object Spelling(int ordinal)
    {
        var payload = RecordPayload(ordinal, out var start);
        return NestedValues.Read(_arena, _entry, payload[start..], payload, 0, _encoding)!;
    }

    public ReadOnlySpan<byte> EntryParts(int ordinal, out ReadOnlySpan<byte> tail, out int start)
    {
        if (_entry.HoldsDescriptors)
        {
            tail = default;
            return RecordPayload(ordinal, out start);
        }

        start = 0;
        return PackedParts(ordinal * _entry.Size, _entry.Size, out tail);
    }

    public static uint NullHash(ulong seed) => ValueComparer.IntegerHash(-1, seed);

    public bool IsNull(int ordinal, in StoredField place)
    {
        if (!place.IsNullable)
        {
            return false;
        }

        Span<byte> scratch = stackalloc byte[1];
        var bits = Bytes(ordinal, place.NullBit / 8, 1, scratch);
        return (bits[0] & (1 << (place.NullBit % 8))) != 0;
    }

    public StoredTextReader Text(int ordinal, int offset)
    {
        var text = Descriptor(ordinal, offset, out var payload);
        return new StoredTextReader(_arena, text, payload, _encoding);
    }

    // The descriptor of a text of an entry, and the payload its inline bytes lie in.
    public ValueDescriptor Descriptor(int ordinal, int offset, out ReadOnlySpan<byte> payload)
    {
        payload = RecordPayload(ordinal, out var start);
        return ResidentDescriptor.Read(payload[(start + offset)..]);
    }

    // Whether both hold the entries of one collection: in the same blocks, or the same bytes inline, where a descriptor
    // says only where they lie.
    public bool HasEntriesOf(in CollectionKeys other)
    {
        if (_entries.Kind != other._entries.Kind || _entries.Length != other._entries.Length)
        {
            return false;
        }

        return _entries.Kind == DescriptorKindEnum.Inline
            ? ValueBlocks.Contiguous(_arena, _entries, _payload).SequenceEqual(ValueBlocks.Contiguous(other._arena, other._entries, other._payload))
            : _entries.Location == other._entries.Location;
    }

    // The bytes of the text of that descriptor of an entry, which does not lie in chunks.
    public ReadOnlySpan<byte> TextBytes(int ordinal, in ValueDescriptor descriptor) =>
        ValueBlocks.Contiguous(_arena, ValueBlocks.ResolveText(_arena, descriptor), RecordPayload(ordinal, out _));

    private bool IsNull(int ordinal) => IsNull(ordinal, Key);

    // The bytes at the offset in the record of an entry; through the scratch when two chunks hold them.
    public ReadOnlySpan<byte> Bytes(int ordinal, int offset, int length, Span<byte> scratch)
    {
        if (_entry.HoldsDescriptors)
        {
            var payload = RecordPayload(ordinal, out var start);
            return payload.Slice(start + offset, length);
        }

        var part = PackedParts(ordinal * _entry.Size + offset, length, out var tail);
        if (tail.IsEmpty)
        {
            return part;
        }

        part.CopyTo(scratch);
        tail.CopyTo(scratch[part.Length..]);
        return scratch[..length];
    }

    private ReadOnlySpan<byte> PackedParts(int at, int length, out ReadOnlySpan<byte> tail)
    {
        tail = default;
        if (!ValueBlocks.LiesInChunks(_entries))
        {
            return ValueBlocks.Contiguous(_arena, _entries, _payload).Slice(at, length);
        }

        var chunks = ValueBlocks.Directory(_arena, _entries);
        var chunk = at / ValueBlocks.ChunkPayload;
        var within = at - chunk * ValueBlocks.ChunkPayload;
        var part = ValueBlocks.Chunk(_arena, chunks, chunk)[within..];
        if (part.Length >= length)
        {
            return part[..length];
        }

        tail = ValueBlocks.Chunk(_arena, chunks, chunk + 1)[..(length - part.Length)];
        return part;
    }

    private ReadOnlySpan<byte> RecordPayload(int ordinal, out int start)
    {
        if (!NestedValues.LiesInChunks(_entries, _entry))
        {
            start = ordinal * _entry.Size;
            return _arena.Payload(ValueBlocks.AddressOf(_entries));
        }

        var chunk = ordinal / _entry.RecordsPerChunk;
        start = (ordinal - chunk * _entry.RecordsPerChunk) * _entry.Size;
        return ValueBlocks.Chunk(_arena, ValueBlocks.Directory(_arena, _entries), chunk);
    }
}
