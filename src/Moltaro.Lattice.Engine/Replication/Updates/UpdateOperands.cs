using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Replication.Updates;

// The logical operands of both requests and committed effects, independent
// of the sender's placement and lookup form.
internal static class UpdateOperands
{
    public static long Length(StructureLayout layout, int position, object? value)
    {
        var declaration = layout.DeclarationOf(position);
        var length = declaration.IsNullable ? 1L : 0;
        if (value is null)
        {
            return length;
        }

        if (value is PrimaryKey keyValue)
        {
            var parts = layout.ReferenceParts(position);
            for (var index = 0; index < parts.Length; index++)
            {
                var size = keyValue.Part(index).Text is { } partText ? TextLength(partText) : parts[index].Width;
                length = checked(length + size);
            }

            return length;
        }

        if (declaration.Type == LatticeFieldTypeEnum.Owned)
        {
            var owned = (LatticeOwnedValue)value;
            foreach (var field in declaration.OwnedType!.FieldsByOrdinal)
            {
                length = checked(length + Length(layout, layout.ChildOf(position, field), owned.Values[field.Ordinal]));
            }

            return length;
        }

        if (declaration.Map is { } map)
        {
            var entry = layout.ElementOf(position);
            length += sizeof(uint);
            foreach (var (key, item) in map.Entries(value))
            {
                length = checked(length + Length(entry, 0, key) + Length(entry, 1, item));
            }

            return length;
        }

        if (declaration.Sequence is { } sequence)
        {
            var entry = layout.ElementOf(position);
            length += sizeof(uint);
            foreach (var item in sequence.Elements(value))
            {
                length = checked(length + Length(entry, 0, item));
            }

            return length;
        }

        return length + (value switch
        {
            string text => TextLength(text),
            byte[] bytes => sizeof(uint) + (long)bytes.Length,
            _ => layout.Place(position).Width,
        });
    }

    private static long TextLength(string text) => (long)sizeof(uint) + Encoding.UTF8.GetByteCount(text);

    public static void Write(IBufferWriter<byte> output, StructureLayout layout, int position, object? value, bool rfcGuids = false)
    {
        var declaration = layout.DeclarationOf(position);
        if (declaration.IsNullable)
        {
            output.GetSpan(1)[0] = value is null ? (byte)0 : (byte)1;
            output.Advance(1);
        }

        if (value is null)
        {
            return;
        }

        if (declaration.Type == LatticeFieldTypeEnum.Owned)
        {
            var owned = (LatticeOwnedValue)value;
            foreach (var field in declaration.OwnedType!.FieldsByOrdinal)
            {
                Write(output, layout, layout.ChildOf(position, field), owned.Values[field.Ordinal], rfcGuids);
            }
        }
        else if (declaration.Map is { } map)
        {
            var entry = layout.ElementOf(position);
            WriteUInt32(output, (uint)entry.CountEntries(value));
            foreach (var (key, item) in map.Entries(value))
            {
                Write(output, entry, 0, key, rfcGuids);
                Write(output, entry, 1, item, rfcGuids);
            }
        }
        else if (declaration.Sequence is { } sequence)
        {
            var entry = layout.ElementOf(position);
            WriteUInt32(output, (uint)sequence.Count(value));
            foreach (var item in sequence.Elements(value))
            {
                Write(output, entry, 0, item, rfcGuids);
            }
        }
        else if (value is PrimaryKey keyValue)
        {
            var parts = layout.ReferenceParts(position);
            for (var index = 0; index < parts.Length; index++)
            {
                ref readonly var field = ref parts[index];
                var part = keyValue.Part(index);
                if (part.Text is { } partText)
                {
                    WriteText(output, partText);
                    continue;
                }

                var bytesOfPart = output.GetSpan(field.Width)[..field.Width];
                StoredScalars.WriteKeyPart(bytesOfPart, field.Type, part);
                NativeOrder(bytesOfPart, field.Field.Declaration.Type, rfcGuids);
                output.Advance(field.Width);
            }
        }
        else if (value is string text)
        {
            WriteText(output, text);
        }
        else if (value is byte[] bytes)
        {
            WriteUInt32(output, (uint)bytes.Length);
            WriteBytes(output, bytes);
        }
        else
        {
            var width = layout.Place(position).Width;
            var bytesOfScalar = output.GetSpan(width)[..width];
            StoredScalars.WriteBoxed(bytesOfScalar, value);
            NativeOrder(bytesOfScalar, declaration.ScalarType, rfcGuids);
            output.Advance(width);
        }
    }

    private static void WriteText(IBufferWriter<byte> output, string text)
    {
        WriteUInt32(output, (uint)Encoding.UTF8.GetByteCount(text));
        Protocol.WriteUtf8(output, text);
    }

    public static object? Read(ref SequenceReader<byte> input, LatticeEntityType type, StructureLayout layout, int position, bool rfcGuids = false)
    {
        var declaration = layout.DeclarationOf(position);
        if (declaration.IsNullable)
        {
            if (!input.TryRead(out var present) || present > 1)
            {
                throw Protocol.Invalid("An update operand has an invalid presence marker.");
            }

            if (present == 0)
            {
                return null;
            }
        }

        if (declaration.Type == LatticeFieldTypeEnum.Owned)
        {
            var owned = new LatticeOwnedValue(declaration.OwnedType!);
            foreach (var member in owned.OwnedType.FieldsByOrdinal)
            {
                owned.Values[member.Ordinal] = Read(ref input, type, layout, layout.ChildOf(position, member), rfcGuids);
            }

            return owned;
        }

        if (declaration.Sequence is not null || declaration.Map is not null)
        {
            return ReadCollection(ref input, type, layout.ElementOf(position), declaration, rfcGuids);
        }

        ref readonly var field = ref layout.Place(position);
        object value;
        if (declaration.ScalarType == LatticeFieldTypeEnum.Reference)
        {
            var fields = layout.ReferenceParts(position);
            var parts = new LatticeKeyPart[fields.Length];
            Span<byte> scalar = stackalloc byte[16];
            for (var index = 0; index < fields.Length; index++)
            {
                ref readonly var part = ref fields[index];
                if (part.Type == StoredTypeEnum.String)
                {
                    parts[index] = ReadText(ref input, type.StringEncoding);
                    continue;
                }

                var bytes = scalar[..part.Width];
                ReadFixed(ref input, bytes, part.Field.Declaration, rfcGuids);
                parts[index] = StoredScalars.ReadKeyPart(bytes, part);
            }

            value = PrimaryKey.FromOwned(parts);
        }
        else if (declaration.ScalarType == LatticeFieldTypeEnum.String)
        {
            value = ReadText(ref input, type.StringEncoding);
        }
        else if (declaration.Type == LatticeFieldTypeEnum.Binary)
        {
            value = ReadBytes(ref input, ValueBlocks.MostValueBytes).ToArray();
        }
        else
        {
            Span<byte> scalar = stackalloc byte[16];
            var bytes = scalar[..field.Width];
            ReadFixed(ref input, bytes, declaration, rfcGuids);
            value = StoredScalars.ReadBoxed(bytes, declaration.ScalarType);
        }

        RecordValues.CheckCopiedLeaf(declaration, value, type, field.Field);
        return value;
    }

    // The bytes of a fixed-width value, in native order, which have to hold a value of the declaration: the check of
    // a root received holds them to the same rule (StoredScalars.Holds).
    private static void ReadFixed(ref SequenceReader<byte> input, scoped Span<byte> bytes, LatticeValueDeclaration declaration, bool rfcGuids)
    {
        if (!input.TryCopyTo(bytes))
        {
            throw Protocol.Invalid("An update operand ends inside its fixed-width bytes.");
        }

        input.Advance(bytes.Length);
        NativeOrder(bytes, declaration.ScalarType, rfcGuids);
        if (!StoredScalars.Holds(bytes, declaration))
        {
            throw Protocol.Invalid("An update operand has fixed-width bytes that are no value of its declared type.");
        }
    }

    private static string ReadText(ref SequenceReader<byte> input, LatticeStringEncodingEnum encoding)
    {
        // A UTF-8 representation of a stored UTF-16 value can take
        // three bytes per code unit. The schema bound is checked after decoding.
        var bound = encoding == LatticeStringEncodingEnum.Utf16
            ? (uint)(ValueBlocks.MostValueBytes / 2 * 3)
            : ValueBlocks.MostValueBytes;
        var bytes = ReadBytes(ref input, bound);
        try
        {
            return Protocol.StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw Protocol.Invalid("An update operand holds malformed UTF-8.");
        }
    }

    private static object ReadCollection(ref SequenceReader<byte> input, LatticeEntityType type, StructureLayout entry, LatticeValueDeclaration declaration, bool rfcGuids)
    {
        var count = ReadUInt32(ref input);
        var smallest = Minimum(entry, 0);
        if (declaration.Map is { } map)
        {
            smallest += Minimum(entry, 1);
            CheckCount(count, entry.MostElements, smallest, input.Remaining);
            var result = map.Create();
            for (var index = 0u; index < count; index++)
            {
                var key = Read(ref input, type, entry, 0, rfcGuids)!;
                var item = Read(ref input, type, entry, 1, rfcGuids);
                if (!map.TryAdd(result, key, item))
                {
                    throw Protocol.Invalid("An update operand repeats a Map key under its declared comparison.");
                }
            }

            return result;
        }

        CheckCount(count, entry.MostElements, smallest, input.Remaining);
        var sequence = declaration.Sequence!;
        var collection = sequence.Create();
        for (var index = 0u; index < count; index++)
        {
            sequence.Add(collection, Read(ref input, type, entry, 0, rfcGuids));
        }

        if (sequence.Count(collection) != count)
        {
            throw Protocol.Invalid("An update operand repeats a Set member under its declared comparison.");
        }

        return collection;
    }

    private static int Minimum(StructureLayout layout, int position)
    {
        var declaration = layout.DeclarationOf(position);
        if (declaration.IsNullable)
        {
            return 1;
        }

        if (declaration.Type == LatticeFieldTypeEnum.Owned)
        {
            var length = 0;
            foreach (var field in declaration.OwnedType!.FieldsByOrdinal)
            {
                length += Minimum(layout, layout.ChildOf(position, field));
            }

            return length;
        }

        if (declaration.ScalarType == LatticeFieldTypeEnum.Reference)
        {
            var minimum = 0;
            foreach (ref readonly var part in layout.ReferenceParts(position))
            {
                minimum += part.Type == StoredTypeEnum.String ? sizeof(uint) : part.Width;
            }

            return minimum;
        }

        return declaration.Type is LatticeFieldTypeEnum.Map or LatticeFieldTypeEnum.Set or LatticeFieldTypeEnum.List or LatticeFieldTypeEnum.Binary ||
            declaration.ScalarType == LatticeFieldTypeEnum.String ? sizeof(uint) : layout.Place(position).Width;
    }

    public static void CheckCount(uint count, int maximum, int minimumSize, long remaining)
    {
        if (count > (uint)maximum || count > remaining / minimumSize)
        {
            throw Protocol.Invalid("An update body announces a count beyond its bound or remaining bytes.");
        }
    }

    public static uint ReadUInt32(ref SequenceReader<byte> input)
    {
        if (!input.TryReadLittleEndian(out int value))
        {
            throw Protocol.Invalid("An update body ends before a four-byte value.");
        }

        return unchecked((uint)value);
    }

    public static void WriteUInt32(IBufferWriter<byte> output, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(output.GetSpan(sizeof(uint)), value);
        output.Advance(sizeof(uint));
    }

    public static void WriteBytes(IBufferWriter<byte> output, ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var place = output.GetSpan(1);
            var count = Math.Min(place.Length, bytes.Length);
            bytes[..count].CopyTo(place);
            output.Advance(count);
            bytes = bytes[count..];
        }
    }

    private static ReadOnlySequence<byte> ReadBytes(ref SequenceReader<byte> input, uint maximum)
    {
        var length = ReadUInt32(ref input);
        if (length > maximum || length > input.Remaining)
        {
            throw Protocol.Invalid("An update operand announces bytes beyond its bound or remaining body.");
        }

        var bytes = input.UnreadSequence.Slice(0, length);
        input.Advance(length);
        return bytes;
    }

    // The journal uses RFC byte order for Guid. Replication uses Guid.TryWriteBytes order,
    // and Decimal is four separate Int32 values in the scalar representation.
    private static void NativeOrder(Span<byte> bytes, LatticeFieldTypeEnum scalar, bool rfcGuids)
    {
        if (rfcGuids && scalar == LatticeFieldTypeEnum.Guid)
        {
            bytes[..4].Reverse();
            bytes[4..6].Reverse();
            bytes[6..8].Reverse();
        }

        if (BitConverter.IsLittleEndian || scalar == LatticeFieldTypeEnum.Guid)
        {
            return;
        }

        var part = scalar == LatticeFieldTypeEnum.Decimal ? sizeof(int) : bytes.Length;
        for (var offset = 0; offset < bytes.Length; offset += part)
        {
            bytes.Slice(offset, part).Reverse();
        }
    }
}
