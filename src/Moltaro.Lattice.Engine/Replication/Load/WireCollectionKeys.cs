using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Replication.Load;

// Keys in checked slices, for the uniqueness check without native placement. A packed group
// has no descriptors, and the key is read from the fixed places of its record. In other
// entries a scalar names its own bytes. Composite parts are read from the checked record
// and its out-of-line stream. Comparisons use the stored-value rules.
internal readonly ref struct WireCollectionKeys(
    StructureLayout element,
    LatticeStringEncodingEnum encoding,
    ulong seed,
    ReadOnlySpan<WireKey> positions,
    bool packed,
    ReadOnlySpan<WireKey> tails = default) : ICollectionKeySource
{
    private readonly ReadOnlySpan<WireKey> _positions = positions;
    private readonly ReadOnlySpan<WireKey> _tails = tails;

    private ref readonly StoredField Key => ref element.Place(0);

    private LatticeValueDeclaration Declaration => element.DeclarationOf(0);

    public static int PackedPerGroup(StructureLayout element) => ValueBlocks.ChunkPayload / element.Size;

    public uint Hash(int ordinal)
    {
        var key = At(ordinal);
        if (key.IsNull)
        {
            return CollectionKeys.NullHash(seed);
        }

        if (Key.Type == StoredTypeEnum.String)
        {
            return TextHash(Declaration, key.Bytes);
        }

        if (Key.Type == StoredTypeEnum.CompositeReference)
        {
            var values = Tail(ordinal);
            Span<byte> scratch = stackalloc byte[16];
            var hash = 0U;
            foreach (ref readonly var field in element.ReferenceParts(0))
            {
                var part = scratch[..field.Width];
                key.Bytes.Slice(field.Offset, field.Width).CopyTo(part);
                var next = field.Type == StoredTypeEnum.String
                    ? TextHash(field.Field.Declaration, Text(ordinal, part, ref values))
                    : ValueComparer.FixedHash(field.Type, part, seed);
                hash = ValueComparer.AppendHash(hash, next, seed);
            }

            return hash;
        }

        Span<byte> bytes = stackalloc byte[Key.Width];
        key.Bytes.CopyTo(bytes);
        return ValueComparer.FixedHash(Key.Type, bytes, seed);
    }

    public bool Equal(int left, int right)
    {
        var first = At(left);
        var second = At(right);
        if (first.IsNull || second.IsNull)
        {
            return first.IsNull == second.IsNull;
        }

        if (Key.Type == StoredTypeEnum.String)
        {
            return TextEqual(Declaration, first.Bytes, second.Bytes);
        }

        if (Key.Type == StoredTypeEnum.CompositeReference)
        {
            var leftValues = Tail(left);
            var rightValues = Tail(right);
            Span<byte> leftScratch = stackalloc byte[16];
            Span<byte> rightScratch = stackalloc byte[16];
            foreach (ref readonly var field in element.ReferenceParts(0))
            {
                var a = leftScratch[..field.Width];
                var b = rightScratch[..field.Width];
                first.Bytes.Slice(field.Offset, field.Width).CopyTo(a);
                second.Bytes.Slice(field.Offset, field.Width).CopyTo(b);
                var equal = field.Type == StoredTypeEnum.String
                    ? TextEqual(field.Field.Declaration, Text(left, a, ref leftValues), Text(right, b, ref rightValues))
                    : a.SequenceEqual(b);
                if (!equal)
                {
                    return false;
                }
            }

            return true;
        }

        Span<byte> leftBytes = stackalloc byte[Key.Width];
        Span<byte> rightBytes = stackalloc byte[Key.Width];
        first.Bytes.CopyTo(leftBytes);
        second.Bytes.CopyTo(rightBytes);
        return ValueComparer.CompareStored(Key.Type, leftBytes, rightBytes) == 0;
    }

    private ReadOnlySequence<byte> Tail(int ordinal) => _tails.IsEmpty ? default : _tails[ordinal].Bytes;

    private ReadOnlySequence<byte> Text(int ordinal, scoped ReadOnlySpan<byte> part, ref ReadOnlySequence<byte> values) =>
        SkippedCollections.TakeBytes(ValueBlocks.Read(part), _positions[ordinal].Bytes, ref values);

    private uint TextHash(LatticeValueDeclaration declaration, in ReadOnlySequence<byte> text) =>
        text.IsSingleSegment
            ? ValueComparer.TextHash(declaration, new StoredTextReader(text.FirstSpan, encoding), seed)
            : ValueComparer.TextHash(declaration, Decode(text).AsSpan(), seed);

    private bool TextEqual(LatticeValueDeclaration declaration, in ReadOnlySequence<byte> left, in ReadOnlySequence<byte> right)
    {
        if (left.IsSingleSegment)
        {
            var text = new StoredTextReader(left.FirstSpan, encoding);
            return right.IsSingleSegment
                ? ValueComparer.CompareText(text, new StoredTextReader(right.FirstSpan, encoding), declaration.TextComparison!) == 0
                : ValueComparer.TextEquals(text, declaration, Decode(right).AsSpan());
        }

        var leftText = Decode(left);
        return right.IsSingleSegment
            ? ValueComparer.TextEquals(new StoredTextReader(right.FirstSpan, encoding), declaration, leftText.AsSpan())
            : declaration.TextComparison!.Equals(leftText.AsSpan(), Decode(right).AsSpan());
    }

    // Like StoredTextReader, interpret UTF-8 with replacement and copy UTF-16 code units.
    // Transport segmentation can fall inside a code unit.
    private string Decode(in ReadOnlySequence<byte> bytes)
    {
        if (encoding == LatticeStringEncodingEnum.Utf8)
        {
            return Encoding.UTF8.GetString(bytes);
        }

        return string.Create((int)(bytes.Length / sizeof(char)), bytes, static (units, source) =>
        {
            var target = MemoryMarshal.AsBytes(units);
            source.Slice(0, target.Length).CopyTo(target);
        });
    }

    private WireKey At(int ordinal)
    {
        if (!packed)
        {
            var key = _positions[ordinal];
            if (_tails.IsEmpty)
            {
                return key;
            }

            // Inline locations use the start of the block, not of this
            // record. Keep the original block in _positions for Text.
            var start = (ordinal % element.RecordsPerChunk) * element.Size;
            return new WireKey(key.Bytes.Slice(start, element.Size), key.IsNull);
        }

        var perGroup = PackedPerGroup(element);
        var group = _positions[ordinal / perGroup].Bytes;
        var record = group.Slice((ordinal % perGroup) * element.Size, element.Size);
        if (IsNull(Key, record))
        {
            return new WireKey(default, IsNull: true);
        }

        var bytes = Key.Type == StoredTypeEnum.CompositeReference ? record : record.Slice(Key.Offset, Key.Width);
        return new WireKey(bytes, IsNull: false);
    }

    public static bool IsNull(in StoredField key, in ReadOnlySequence<byte> record)
    {
        if (!key.IsNullable)
        {
            return false;
        }

        var reader = new SequenceReader<byte>(record.Slice(key.NullBit / 8));
        reader.TryRead(out var bits);
        return (bits & (1 << (key.NullBit % 8))) != 0;
    }
}
