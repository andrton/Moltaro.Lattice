using Moltaro.Lattice.Access.Values;

namespace Moltaro.Lattice.Access;

/// <summary>
/// One end of a range of index values: the value and whether the value itself belongs to
/// the range.
/// </summary>
/// <remarks>
/// A bound is a small value, made by <see cref="Inclusive{T}"/> or <see cref="Exclusive{T}"/>.
/// Making either bound allocates nothing for scalar field types or strings. For a composite
/// reference it may box the immutable <see cref="PrimaryKey"/> once, at most one object and
/// 144 managed bytes. Its parts are never boxed separately. A value already boxed, binding
/// the bound to an index and reusing it need no new box.
/// The default value of <see cref="IndexBound"/>, which neither makes, has no value and tells
/// nothing: a range with it is an <see cref="ArgumentException"/> when the key is used, and
/// reading its <see cref="Value"/> or whether it <see cref="IsInclusive"/> is an
/// <see cref="InvalidOperationException"/>. Its value is accepted and refused as a value of an
/// <see cref="IndexKey"/> is.
/// </remarks>
public readonly struct IndexBound
{
    private readonly bool _isInclusive;

    internal IndexBound(IndexValue held, bool isInclusive)
    {
        Held = held;
        _isInclusive = isInclusive;
    }

    /// <summary>The boundary value, as it was given.</summary>
    /// <remarks>
    /// Reading this property boxes a scalar value type each time. A composite reference
    /// returns the box held by the bound. A search does not read this property.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The bound is the default of <see cref="IndexBound"/>, which has no value.
    /// </exception>
    public object Value =>
        Held.ToObject() ?? throw new InvalidOperationException("The bound has no value: it is the default of IndexBound, which Inclusive and Exclusive never make.");

    /// <summary>Whether the boundary value itself belongs to the range.</summary>
    /// <exception cref="InvalidOperationException">
    /// The bound is the default of <see cref="IndexBound"/>, which tells nothing.
    /// </exception>
    public bool IsInclusive =>
        Held.IsNull
            ? throw new InvalidOperationException("The bound tells nothing: it is the default of IndexBound, which Inclusive and Exclusive never make.")
            : _isInclusive;

    // A search reads the held value directly, avoiding a box for scalar types.
    internal IndexValue Held { get; }

    /// <summary>A bound that includes the value: "from this value on" or "up to and including it".</summary>
    /// <typeparam name="T">The type of the value: the type of the indexed field, or one the remarks of <see cref="IndexKey"/> accept for it.</typeparam>
    /// <param name="value">The boundary value.</param>
    public static IndexBound Inclusive<T>(T value)
        where T : notnull =>
        new(IndexValue.Of(value), isInclusive: true);

    /// <summary>A bound that excludes the value: "after this value" or "before it".</summary>
    /// <typeparam name="T">The type of the value: the type of the indexed field, or one the remarks of <see cref="IndexKey"/> accept for it.</typeparam>
    /// <param name="value">The boundary value.</param>
    public static IndexBound Exclusive<T>(T value)
        where T : notnull =>
        new(IndexValue.Of(value), isInclusive: false);
}
