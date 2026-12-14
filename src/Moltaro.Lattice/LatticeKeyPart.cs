using System.Runtime.CompilerServices;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice;

/// <summary>
/// One immutable scalar of a <see cref="PrimaryKey"/>. Its CLR type is preserved.
/// The default value cannot be used as a part.
/// </summary>
public readonly struct LatticeKeyPart
{
    private readonly LatticeFieldTypeEnum _type;
    private readonly LatticeFieldTypeEnum _suppliedType;
    private readonly Guid _bits;
    private readonly object? _reference;

    private LatticeKeyPart(LatticeFieldTypeEnum type, Guid bits, object? reference, LatticeFieldTypeEnum suppliedType = 0)
    {
        _type = type;
        _suppliedType = suppliedType;
        _bits = bits;
        _reference = reference;
    }

    // Only the first slot of a wide key uses the reference for an array.
    // It has no scalar type and cannot be supplied by a caller as a part.
    internal static LatticeKeyPart Wide(LatticeKeyPart[] owned) => new(0, default, owned);

    internal ReadOnlySpan<LatticeKeyPart> Parts => _reference as LatticeKeyPart[];

    internal LatticeFieldTypeEnum Type => _type;

    // A reference is normalized before a record or command can expose it.
    // Only the request fingerprint needs the supplied width. It occupies
    // padding in the slot and is absent from equality, hashing and storage.
    internal LatticeFieldTypeEnum SuppliedType => _suppliedType == 0 ? _type : _suppliedType;

    internal LatticeKeyPart WithSuppliedType(LatticeFieldTypeEnum type) => new(_type, _bits, _reference, type);

    internal bool IsScalar => _type != 0;

    internal string? Text => _reference as string;

    // Key parts admit no numeric conversions except a change of integer
    // width or sign that keeps the value. The range is checked before narrowing.
    internal bool TryFit(LatticeFieldTypeEnum type, out LatticeKeyPart part)
    {
        if (type == _type)
        {
            part = this;
            return true;
        }

        part = default;
        if (!FieldTypes.IsInteger(type) || !FieldTypes.IsInteger(_type))
        {
            return false;
        }

        var value = Integer;
        if (!IntegerRange.Of(type).Contains(value))
        {
            return false;
        }

        part = FromInteger(type, value);
        return true;
    }

    // The caller has checked that the value fits this integer type.
    internal static LatticeKeyPart FromInteger(LatticeFieldTypeEnum type, Int128 value) => type switch
    {
        LatticeFieldTypeEnum.Int8 => (sbyte)value,
        LatticeFieldTypeEnum.UInt8 => (byte)value,
        LatticeFieldTypeEnum.Int16 => (short)value,
        LatticeFieldTypeEnum.UInt16 => (ushort)value,
        LatticeFieldTypeEnum.Int32 => (int)value,
        LatticeFieldTypeEnum.UInt32 => (uint)value,
        LatticeFieldTypeEnum.Int64 => (long)value,
        _ => (ulong)value,
    };

    // For an integer part only. Int128 represents both signed and unsigned 64-bit keys.
    internal Int128 Integer => _type switch
    {
        LatticeFieldTypeEnum.Int8 => Get<sbyte>(),
        LatticeFieldTypeEnum.UInt8 => Get<byte>(),
        LatticeFieldTypeEnum.Int16 => Get<short>(),
        LatticeFieldTypeEnum.UInt16 => Get<ushort>(),
        LatticeFieldTypeEnum.Int32 => Get<int>(),
        LatticeFieldTypeEnum.UInt32 => Get<uint>(),
        LatticeFieldTypeEnum.Int64 => Get<long>(),
        _ => Get<ulong>(),
    };

    internal T Get<T>()
    {
        if (typeof(T) != FieldTypes.ValueType(_type))
        {
            throw new InvalidCastException($"A key part of type {_type} cannot be read as {typeof(T).Name}.");
        }

        if (typeof(T) == typeof(string))
        {
            return (T)_reference!;
        }

        // Fixed wrote exactly T at the start of these bytes.
        var bits = _bits;
        return Unsafe.As<Guid, T>(ref bits);
    }

    internal bool SameValue(in LatticeKeyPart other) =>
        _type == other._type && _bits == other._bits && Equals(_reference, other._reference);

    internal void AddTo(ref HashCode hash)
    {
        hash.Add(_type);
        hash.Add(_bits);
        hash.Add(_reference);
    }

    // The catalog admits only fixed values of at most 16 bytes, the size of
    // a Guid. Keep unused bytes zero for equality of the complete slot.
    private static LatticeKeyPart Fixed<T>(LatticeFieldTypeEnum type, T value)
        where T : unmanaged
    {
        Guid bits = default;
        Unsafe.As<Guid, T>(ref bits) = value;
        return new LatticeKeyPart(type, bits, null);
    }

    /// <summary>Uses the value of an already boxed integer, Guid or string, for example from a record.</summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    /// <exception cref="ArgumentException">The value is outside the primary key catalog.</exception>
    public static LatticeKeyPart From(object value) => value switch
    {
        sbyte number => number,
        byte number => number,
        short number => number,
        ushort number => number,
        int number => number,
        uint number => number,
        long number => number,
        ulong number => number,
        string text => text,
        Guid id => id,
        null => throw new ArgumentNullException(nameof(value)),
        _ => throw new ArgumentException("A primary key part must be an integer, string or Guid.", nameof(value)),
    };

    /// <summary>Uses the <see cref="sbyte"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(sbyte value) => Fixed(LatticeFieldTypeEnum.Int8, value);

    /// <summary>Uses the <see cref="byte"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(byte value) => Fixed(LatticeFieldTypeEnum.UInt8, value);

    /// <summary>Uses the <see cref="short"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(short value) => Fixed(LatticeFieldTypeEnum.Int16, value);

    /// <summary>Uses the <see cref="ushort"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(ushort value) => Fixed(LatticeFieldTypeEnum.UInt16, value);

    /// <summary>Uses the <see cref="int"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(int value) => Fixed(LatticeFieldTypeEnum.Int32, value);

    /// <summary>Uses the <see cref="uint"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(uint value) => Fixed(LatticeFieldTypeEnum.UInt32, value);

    /// <summary>Uses the <see cref="long"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(long value) => Fixed(LatticeFieldTypeEnum.Int64, value);

    /// <summary>Uses the <see cref="ulong"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(ulong value) => Fixed(LatticeFieldTypeEnum.UInt64, value);

    /// <summary>Uses the <see cref="string"/> value as one key part.</summary>
    /// <exception cref="ArgumentNullException">The string is null.</exception>
    public static implicit operator LatticeKeyPart(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new LatticeKeyPart(LatticeFieldTypeEnum.String, default, value);
    }

    /// <summary>Uses the <see cref="Guid"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(Guid value) => Fixed(LatticeFieldTypeEnum.Guid, value);
}
