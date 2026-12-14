namespace Moltaro.Lattice.Schema;

/// <summary>
/// An enum type declared in the schema: named integer values that a field of type
/// <see cref="LatticeFieldTypeEnum.Enum"/> holds. An open enum also accepts values without names
/// and flags with undeclared bits.
/// </summary>
/// <remarks>
/// <para>
/// The schema is the authority for an enum type, not a .NET enum. An entity stores the
/// integer value; the names are metadata of the schema and are not stored with it. Only a
/// valid value is stored, see <see cref="IsValid"/>: a write with another value fails
/// validation, and the value is never changed into a valid one.
/// </para>
/// <para>
/// Values compare and sort as numbers of the underlying type, with its sign: neither the
/// names nor the order of declaration decide the order. A Flags value compares as its whole
/// mask.
/// </para>
/// </remarks>
public sealed class LatticeEnumType
{
    private readonly IntegerRange _range;

    // The bits a closed Flags value may have: those of its members. SchemaBuilder has checked that a
    // member with several bits has only bits of members with one, so these are the declared
    // flags.
    private readonly UInt128 _flagBits;

    internal LatticeEnumType(int id, string name, LatticeFieldTypeEnum underlyingType, bool isFlags, bool isOpen, LatticeEnumMember[] members)
    {
        Id = id;
        Name = name;
        UnderlyingType = underlyingType;
        IsFlags = isFlags;
        IsOpen = isOpen;
        Members = new ReadOnlyArray<LatticeEnumMember>(members);
        _range = IntegerRange.Of(underlyingType);
        Values = [.. members.Select(member => member.Value).Distinct().Order()];

        foreach (var member in members)
        {
            _flagBits |= _range.BitsOf(member.Value);
        }
    }

    /// <summary>The stable identity of the enum type within the schema.</summary>
    public int Id { get; }

    /// <summary>The enum type name, unique within the schema. A field of the enum type names it.</summary>
    public string Name { get; }

    /// <summary>
    /// The integer type a value is stored as: one of the eight integer types, from
    /// <see cref="LatticeFieldTypeEnum.Int8"/> to <see cref="LatticeFieldTypeEnum.UInt64"/>.
    /// <see cref="LatticeFieldTypeEnum.Int32"/> when the descriptor does not name one.
    /// </summary>
    public LatticeFieldTypeEnum UnderlyingType { get; }

    /// <summary>
    /// Whether the enum type is a set of flags. In a Flags enum type
    /// every member that names an independent flag has exactly one bit, and a member that
    /// names a combination contains only declared bits.
    /// </summary>
    public bool IsFlags { get; }

    /// <summary>
    /// Whether the descriptor sets <c>Open</c> to true. This allows every value of the
    /// underlying integer, including zero and unknown bits. It leaves the declared members,
    /// the rules for their definitions and the exact agreement with a bound .NET enum intact.
    /// </summary>
    public bool IsOpen { get; }

    /// <summary>
    /// The declared members, in declaration order. An enum type declares at least one member:
    /// one without members is not valid, whether it is a Flags type or not.
    /// </summary>
    public IReadOnlyList<LatticeEnumMember> Members { get; }

    // The declared values, each once however many names it has, in ascending numeric order.
    internal Int128[] Values { get; }

    /// <summary>
    /// Whether a value may be stored in a field of this enum type. For an open type any
    /// value in range is valid. A closed type accepts only declared values or, for Flags,
    /// any combination of the declared bits including zero. A value outside the range of the
    /// underlying type is never valid.
    /// </summary>
    /// <param name="value">The value, as an integer of any width.</param>
    /// <returns><see langword="true"/> when the value is valid.</returns>
    public bool IsValid(Int128 value)
    {
        // Checked before the bits are taken, so that a value outside the range is never cut
        // to the width and accepted for the bits that remain.
        if (!_range.Contains(value))
        {
            return false;
        }

        if (IsOpen)
        {
            return true;
        }

        return IsFlags
            ? (_range.BitsOf(value) & ~_flagBits) == UInt128.Zero
            : Array.BinarySearch(Values, value) >= 0;
    }
}
