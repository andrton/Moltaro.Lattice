namespace Moltaro.Lattice;

/// <summary>
/// One immutable scalar of a <see cref="PrimaryKey"/>. Its CLR type is preserved.
/// The default value cannot be used as a part.
/// </summary>
public readonly struct LatticeKeyPart
{
    private const string Unavailable = "Composite primary keys are not implemented yet.";

    /// <summary>Uses the value of an already boxed integer, Guid or string, for example from a record.</summary>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    /// <exception cref="ArgumentException">The value is outside the primary key catalog.</exception>
    public static LatticeKeyPart From(object value) => throw new NotSupportedException(Unavailable);

    /// <summary>Uses the <see cref="sbyte"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(sbyte value) => throw new NotSupportedException(Unavailable);

    /// <summary>Uses the <see cref="byte"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(byte value) => throw new NotSupportedException(Unavailable);

    /// <summary>Uses the <see cref="short"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(short value) => throw new NotSupportedException(Unavailable);

    /// <summary>Uses the <see cref="ushort"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(ushort value) => throw new NotSupportedException(Unavailable);

    /// <summary>Uses the <see cref="int"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(int value) => throw new NotSupportedException(Unavailable);

    /// <summary>Uses the <see cref="uint"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(uint value) => throw new NotSupportedException(Unavailable);

    /// <summary>Uses the <see cref="long"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(long value) => throw new NotSupportedException(Unavailable);

    /// <summary>Uses the <see cref="ulong"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(ulong value) => throw new NotSupportedException(Unavailable);

    /// <summary>Uses the <see cref="string"/> value as one key part.</summary>
    /// <exception cref="ArgumentNullException">The string is null.</exception>
    public static implicit operator LatticeKeyPart(string value) => throw new NotSupportedException(Unavailable);

    /// <summary>Uses the <see cref="Guid"/> value as one key part.</summary>
    public static implicit operator LatticeKeyPart(Guid value) => throw new NotSupportedException(Unavailable);
}
