using Moltaro.Lattice.Access.Values;

namespace Moltaro.Lattice.Access;

/// <summary>
/// What to look for in an index: a value for each of its first fields, in their order, and
/// optionally a range on the field after them. One of the fields may be given several values, any
/// of which matches.
/// </summary>
/// <remarks>
/// <para>
/// For an index on (Section, Name):
/// </para>
/// <list type="bullet">
/// <item><c>IndexKey.Equal("mail", "sender")</c> — the entities with exactly this section and name.</item>
/// <item><c>IndexKey.Equal("mail")</c> — all entities of the section, ordered by name.</item>
/// <item><c>IndexKey.Equal("mail").Range(IndexBound.Inclusive("a"), IndexBound.Exclusive("n"))</c> —
/// those of them whose name is from "a" up to, but not including, "n".</item>
/// <item><c>IndexKey.In(["mail", "chat"])</c> — the entities of both sections.</item>
/// <item><c>IndexKey.Equal("mail").ThenIn(["sender", "reply"])</c> — those of one section with
/// either name.</item>
/// <item><c>IndexKey.All</c> — the whole index in its order.</item>
/// </list>
/// <para>
/// <c>Equal</c> gives values to up to four leading fields, and <see cref="ThenEqual{T}"/> to one field
/// more at each call, so a key can be as wide as its index. One field of a key, whichever you
/// choose, may have a set of values, made by <see cref="In{T}"/> or <see cref="ThenIn{T}"/>; values of
/// further fields or a range can follow it. For a set on a second field, give a condition to a
/// <c>Find</c> of <see cref="ILatticeIndex{TEntity}"/>. Nothing can follow a range.
/// </para>
/// <para>
/// A set finds what a search for each of its values would find together, each entity once, in the
/// order of the index or its reverse, never in the order the values were given in. Values that the
/// comparison of the field holds equal are one: <c>1</c> and <c>1L</c>, "Paid" and "PAID" in a field
/// compared without case, <c>1.0m</c> and <c>1.00m</c>, the two zeros, every NaN. The number of
/// values has no limit; a search counts them against
/// <see cref="LatticeDatabaseOptions.ReadMemoryLimit"/>.
/// </para>
/// <para>
/// An empty set finds nothing and is no error; in a condition it makes the whole search find nothing.
/// If nothing chosen means "any" in the application, leave the set or the condition out.
/// </para>
/// <para>
/// A composite Reference is one field. Supply its complete <see cref="PrimaryKey"/>.
/// Each part follows the target's key rules, including integer fit and text comparison.
/// Values are given in the order of the index fields and have the types of those fields. A
/// number of another type is accepted when it is the same number in the type of the field: an
/// integer of another width that fits; any integer for a Decimal field; an integer that a
/// Float32 or a Float64 field holds exactly; a Float32 for a Float64 field; a Float64 for a
/// Float32 field when it converts back to itself, with NaN, an infinity and the sign of zero
/// kept. Nothing else is converted: a Decimal or a floating-point value is not accepted for an
/// integer field, 42.0 included, nor a Decimal for a floating-point field, nor the reverse. A
/// value for an Enum field is its integer, and it has to be one the enum type allows; a .NET
/// enum value is not accepted. A String value that is not well-formed
/// text, with a surrogate without its pair, is an <see cref="ArgumentException"/> when the key
/// is used, as a value of another type is. A key that an index cannot serve, such as a value
/// for the second field without one for the first or more values than the index has fields, is
/// rejected when it is used; nothing falls back to reading every entity.
/// </para>
/// <para>
/// A value may be <see langword="null"/> exactly where a value of that part of the index can
/// be null: the indexed field is nullable, or a step of the path of the part is a nullable
/// owned value, which is absent in such an entity, see <see cref="Schema.LatticeIndexPart"/>.
/// <see langword="null"/> for any other part is an <see cref="ArgumentException"/>. A
/// <see langword="null"/> that has a type, a <see cref="Nullable{T}"/> without a value or a null
/// <see cref="string"/>, is accepted only where a value of that type would be. A null given as
/// any other reference type is refused, as a null of a type no field has. All of this holds for a
/// value of a set too.
/// </para>
/// <para>
/// Making a key of up to four values allocates nothing for scalar field types, their nullable
/// forms or strings. Past the fourth value <see cref="ThenEqual{T}"/> may allocate one small array a
/// call. A set takes one copy of its values. For each new non-null composite reference, a value of
/// a set included, the key may box the immutable <see cref="PrimaryKey"/> once, at most one object
/// and 144 managed bytes. Its parts are never boxed separately. A typed null, a value already boxed and a bound passed
/// to <see cref="Range"/> need no new box. Values of other types are held as objects
/// and refused when the key is used.
/// </para>
/// <para>
/// A key can be kept, copied and used for any number of searches from any thread.
/// Binding it to an index and reusing it never box the arguments again.
/// </para>
/// <para>
/// A key starts with <see cref="All"/>, an <c>Equal</c> or <see cref="In{T}"/>. The default value
/// of <see cref="IndexKey"/>, which none of them makes, is no key, and is an error wherever it is
/// used, as the default of <see cref="IndexBound"/> is: given to a member of
/// <see cref="ILatticeIndex{TEntity}"/>, it is an <see cref="ArgumentException"/>; a value, a set
/// or a range added to it is an <see cref="InvalidOperationException"/>. <see cref="All"/> is the key
/// of every entry of an index, and is not the default. What every struct inherits from <see cref="object"/>,
/// <c>Equals</c>, <c>GetHashCode</c> and <c>ToString</c>, does not read the key and refuses
/// nothing.
/// </para>
/// </remarks>
public readonly struct IndexKey
{
    // The values one Equal takes at most, in the order of the index fields.
    private const int MostValues = 4;

    private const string SetNotImplemented = "A set of values in an index key is not implemented yet.";

    // How many of the values below the key has: one for each leading field, at most MostValues.
    private readonly int _count;

    // Whether a factory made the key; false only for the default value, which is no key.
    private readonly bool _made;

    private readonly IndexValue _value1;

    private readonly IndexValue _value2;

    private readonly IndexValue _value3;

    private readonly IndexValue _value4;

    internal IndexKey(int count, IndexValue value1, IndexValue value2, IndexValue value3, IndexValue value4, IndexBound? from, IndexBound? to)
    {
        _count = count;
        _made = true;
        _value1 = value1;
        _value2 = value2;
        _value3 = value3;
        _value4 = value4;
        From = from;
        To = to;
    }

    /// <summary>
    /// The whole index, in its order: the key of every entry. It is not the default value of
    /// <see cref="IndexKey"/>, which is no key.
    /// </summary>
    public static IndexKey All => new(0, default, default, default, default, null, null);

    // Whether this is the default value, which no factory makes and which is no key.
    internal bool IsDefault => !_made;

    // The values of the leading index fields that must be equal: as many as the key has.
    internal int Count => _count;

    // Range on the field after the equal ones; either end may be open.
    internal IndexBound? From { get; }

    internal IndexBound? To { get; }

    /// <summary>Entities whose first index field has this value.</summary>
    /// <typeparam name="T1">The type of the value of the first index field: the type of that field, or one the remarks accept for it.</typeparam>
    /// <param name="value1">The value of the first index field.</param>
    public static IndexKey Equal<T1>(T1 value1) =>
        new(1, IndexValue.Of(value1), default, default, default, null, null);

    /// <summary>Entities whose first two index fields have these values.</summary>
    /// <typeparam name="T1">The type of the value of the first index field: the type of that field, or one the remarks accept for it.</typeparam>
    /// <typeparam name="T2">The type of the value of the second index field: the type of that field, or one the remarks accept for it.</typeparam>
    /// <param name="value1">The value of the first index field.</param>
    /// <param name="value2">The value of the second index field.</param>
    public static IndexKey Equal<T1, T2>(T1 value1, T2 value2) =>
        new(2, IndexValue.Of(value1), IndexValue.Of(value2), default, default, null, null);

    /// <summary>Entities whose first three index fields have these values.</summary>
    /// <typeparam name="T1">The type of the value of the first index field: the type of that field, or one the remarks accept for it.</typeparam>
    /// <typeparam name="T2">The type of the value of the second index field: the type of that field, or one the remarks accept for it.</typeparam>
    /// <typeparam name="T3">The type of the value of the third index field: the type of that field, or one the remarks accept for it.</typeparam>
    /// <param name="value1">The value of the first index field.</param>
    /// <param name="value2">The value of the second index field.</param>
    /// <param name="value3">The value of the third index field.</param>
    public static IndexKey Equal<T1, T2, T3>(T1 value1, T2 value2, T3 value3) =>
        new(3, IndexValue.Of(value1), IndexValue.Of(value2), IndexValue.Of(value3), default, null, null);

    /// <summary>Entities whose first four index fields have these values.</summary>
    /// <typeparam name="T1">The type of the value of the first index field: the type of that field, or one the remarks accept for it.</typeparam>
    /// <typeparam name="T2">The type of the value of the second index field: the type of that field, or one the remarks accept for it.</typeparam>
    /// <typeparam name="T3">The type of the value of the third index field: the type of that field, or one the remarks accept for it.</typeparam>
    /// <typeparam name="T4">The type of the value of the fourth index field: the type of that field, or one the remarks accept for it.</typeparam>
    /// <param name="value1">The value of the first index field.</param>
    /// <param name="value2">The value of the second index field.</param>
    /// <param name="value3">The value of the third index field.</param>
    /// <param name="value4">The value of the fourth index field.</param>
    public static IndexKey Equal<T1, T2, T3, T4>(T1 value1, T2 value2, T3 value3, T4 value4) =>
        new(MostValues, IndexValue.Of(value1), IndexValue.Of(value2), IndexValue.Of(value3), IndexValue.Of(value4), null, null);

    /// <summary>Entities whose first index field has one of these values.</summary>
    /// <remarks>
    /// The key takes a copy of the values, so a later change of the caller's array changes nothing.
    /// An empty set finds nothing.
    /// </remarks>
    /// <typeparam name="T">The type of the values: the type of the first index field, or one the remarks accept for it.</typeparam>
    /// <param name="values">The values of the first index field, in any order; equal ones count once.</param>
    /// <exception cref="NotSupportedException">Not implemented yet.</exception>
    public static IndexKey In<T>(ReadOnlySpan<T> values) =>
        throw new NotSupportedException(SetNotImplemented);

    /// <summary>
    /// Narrows the key to the entities whose next index field, the one after the fields that already
    /// have a value, has one of these values.
    /// </summary>
    /// <remarks>
    /// The key it is called on does not change. The new key takes a copy of the values, so a later
    /// change of the caller's array changes nothing. An empty set finds nothing.
    /// </remarks>
    /// <typeparam name="T">The type of the values: the type of the next index field, or one the remarks accept for it.</typeparam>
    /// <param name="values">The values of the next index field, in any order; equal ones count once.</param>
    /// <exception cref="InvalidOperationException">
    /// The key already has a set of values or a range, or it is the default of <see cref="IndexKey"/>,
    /// which is no key.
    /// </exception>
    /// <exception cref="NotSupportedException">Not implemented yet.</exception>
    public IndexKey ThenIn<T>(ReadOnlySpan<T> values)
    {
        ThrowIfDefault();
        ThrowIfRanged();

        throw new NotSupportedException(SetNotImplemented);
    }

    /// <summary>
    /// Narrows the key to the entities whose next index field, the one after the fields that already
    /// have a value, has this value.
    /// </summary>
    /// <remarks>
    /// The key it is called on does not change. The next field may be the fifth of the index or a
    /// later one, which <c>Equal</c> does not reach.
    /// </remarks>
    /// <typeparam name="T">The type of the value: the type of the next index field, or one the remarks accept for it.</typeparam>
    /// <param name="value">The value of the next index field.</param>
    /// <exception cref="InvalidOperationException">
    /// The key already has a range, or it is the default of <see cref="IndexKey"/>, which is no key.
    /// </exception>
    /// <exception cref="NotSupportedException">Not implemented yet.</exception>
    public IndexKey ThenEqual<T>(T value)
    {
        ThrowIfDefault();
        ThrowIfRanged();

        throw new NotSupportedException("Adding a value to an index key is not implemented yet.");
    }

    /// <summary>
    /// Narrows the key to a range of values of the next index field: the one after the
    /// fields that already have a value. Entities without a value in that field are not in
    /// any range.
    /// </summary>
    /// <remarks>
    /// The key it is called on does not change: the range is in the key it returns.
    /// </remarks>
    /// <param name="from">Where the range starts; <see langword="null"/> for no lower end.</param>
    /// <param name="to">Where the range ends; <see langword="null"/> for no upper end.</param>
    /// <exception cref="InvalidOperationException">
    /// The key already has a range, or it is the default of <see cref="IndexKey"/>, which is no key.
    /// </exception>
    /// <exception cref="ArgumentException">Both ends are <see langword="null"/>.</exception>
    public IndexKey Range(IndexBound? from, IndexBound? to)
    {
        ThrowIfDefault();

        if (from is null && to is null)
        {
            throw new ArgumentException("A range needs at least one end.");
        }

        ThrowIfRanged();

        return new IndexKey(_count, _value1, _value2, _value3, _value4, from, to);
    }

    // The value of a leading index field, 0 to Count less one, as the key holds it.
    internal IndexValue ValueAt(int part) => part switch
    {
        0 when _count > 0 => _value1,
        1 when _count > 1 => _value2,
        2 when _count > 2 => _value3,
        3 when _count > 3 => _value4,
        _ => throw new ArgumentOutOfRangeException(nameof(part), part, $"The key has {_count} values."),
    };

    private void ThrowIfDefault()
    {
        if (!_made)
        {
            throw new InvalidOperationException("The key is the default of IndexKey, which is no key: make one with IndexKey.All, IndexKey.Equal or IndexKey.In.");
        }
    }

    // A range ends a key: nothing can follow it.
    private void ThrowIfRanged()
    {
        if (From is not null || To is not null)
        {
            throw new InvalidOperationException("The key already has a range.");
        }
    }
}
