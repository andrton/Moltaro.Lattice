using System.Runtime.CompilerServices;

namespace Moltaro.Lattice;

/// <summary>
/// One immutable scalar of a <see cref="PrimaryKey"/>. Its CLR type is preserved.
/// The default value cannot be used as a part.
/// </summary>
public readonly struct LatticeKeyPart
{
    private readonly Type? _type;
    private readonly Guid _bits;
    private readonly object? _reference;

    private LatticeKeyPart(Type? type, Guid bits, object? reference)
    {
        _type = type;
        _bits = bits;
        _reference = reference;
    }

    // Only the first slot of a wide key uses the reference for an array.
    // It has no scalar type and cannot be supplied by a caller as a part.
    internal static LatticeKeyPart Wide(ReadOnlySpan<LatticeKeyPart> parts) => new(null, default, parts.ToArray());

    internal ReadOnlySpan<LatticeKeyPart> Parts => _reference as LatticeKeyPart[];

    internal bool IsScalar => _type is not null;

    internal T Get<T>()
    {
        if (typeof(T) != _type)
        {
            throw new InvalidCastException($"The key part is {_type!.Name}, not {typeof(T).Name}.");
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
    private static LatticeKeyPart Fixed<T>(T value)
        where T : unmanaged
    {
        Guid bits = default;
        Unsafe.As<Guid, T>(ref bits) = value;
        return new LatticeKeyPart(typeof(T), bits, null);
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
    public static implicit operator LatticeKeyPart(sbyte value) => Fixed(value);

    /// <summary>Uses the <see cref="byte"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(byte value) => Fixed(value);

    /// <summary>Uses the <see cref="short"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(short value) => Fixed(value);

    /// <summary>Uses the <see cref="ushort"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(ushort value) => Fixed(value);

    /// <summary>Uses the <see cref="int"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(int value) => Fixed(value);

    /// <summary>Uses the <see cref="uint"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(uint value) => Fixed(value);

    /// <summary>Uses the <see cref="long"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(long value) => Fixed(value);

    /// <summary>Uses the <see cref="ulong"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(ulong value) => Fixed(value);

    /// <summary>Uses the <see cref="string"/> value as one key part.</summary>
    /// <exception cref="ArgumentNullException">The string is null.</exception>
    public static implicit operator LatticeKeyPart(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new LatticeKeyPart(typeof(string), default, value);
    }

    /// <summary>Uses the <see cref="Guid"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(Guid value) => Fixed(value);
}
