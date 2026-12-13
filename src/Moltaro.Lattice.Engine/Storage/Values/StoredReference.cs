using System.Runtime.CompilerServices;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Storage.Values;

// The ordered parts of a composite reference in a root or a collection entry.
// The caller has already checked its single presence bit. A packed slice
// begins at the first key part and has no descriptors, arena or payload.
// See docs/design/arena-protocol.md, "Stored structures and root transfer."
internal static class StoredReference
{
    // Small values use just the four inline slots of PrimaryKey. Wider
    // values take ownership of the one array in which we read the fields.
    public static PrimaryKey Read(ReadOnlySpan<StoredField> fields, ReadOnlySpan<byte> structure, int origin,
        Arena arena, ReadOnlySpan<byte> payload, LatticeStringEncodingEnum encoding)
    {
        Span<LatticeKeyPart> inline = [default, default, default, default];
        var owned = fields.Length > inline.Length ? new LatticeKeyPart[fields.Length] : null;
        var parts = owned is null ? inline[..fields.Length] : owned;
        for (var index = 0; index < fields.Length; index++)
        {
            ref readonly var field = ref fields[index];
            var bytes = structure.Slice(field.Offset - origin, field.Width);
            parts[index] = field.Type == StoredTypeEnum.String
                ? StoredText.Read(arena, ResidentDescriptor.Read(bytes), payload, encoding)
                : StoredScalars.ReadKeyPart(bytes, field);
        }

        return owned is null ? PrimaryKey.Create(parts) : PrimaryKey.FromOwned(owned);
    }

    // The typed List, Set and Map cursors use these same slices. The type
    // test specializes away for scalars and never boxes a member.
    public static TValue ReadPacked<TValue>(ReadOnlySpan<byte> bytes, in ReadOnlyMemory<StoredField> parts)
        where TValue : struct
    {
        if (typeof(TValue) != typeof(PrimaryKey))
        {
            return StoredScalars.ReadValue<TValue>(bytes);
        }

        var fields = parts.Span;
        var key = Read(fields, bytes, fields[0].Offset, null!, default, default);
        return Unsafe.As<PrimaryKey, TValue>(ref key);
    }

    public static void WritePacked<TValue>(Span<byte> bytes, TValue value, in ReadOnlyMemory<StoredField> parts)
        where TValue : struct
    {
        if (typeof(TValue) != typeof(PrimaryKey))
        {
            StoredScalars.WriteValue(bytes, value);
            return;
        }

        ref readonly var key = ref Unsafe.As<TValue, PrimaryKey>(ref value);
        var fields = parts.Span;
        var origin = fields[0].Offset;
        for (var index = 0; index < fields.Length; index++)
        {
            ref readonly var field = ref fields[index];
            StoredScalars.WriteKeyPart(bytes.Slice(field.Offset - origin, field.Width), field.Type, key.Part(index));
        }
    }
}
