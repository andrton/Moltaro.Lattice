namespace Moltaro.Lattice;

/// <summary>
/// An immutable key of two or more fields, reusable across threads. Pass the fields
/// in <see cref="Schema.LatticeEntityType.PrimaryKey"/> order. For a single field use
/// its scalar value directly. The default value has no parts and is never a valid key.
/// </summary>
/// <remarks>
/// Equality here distinguishes integer widths and uses ordinal text. The database instead
/// accepts integers that fit each declared width and uses each field's text comparison.
/// A lookup requires every field and well-formed text. A stored reference returns the
/// declared CLR types. No lookup parses text or follows a reference implicitly.
/// Direct primary-key lookup does not box the key. For the cost of capturing a
/// composite reference in a secondary search, see <see cref="Access.IndexKey"/>
/// and <see cref="Access.IndexBound"/>.
/// </remarks>
public readonly struct PrimaryKey : IEquatable<PrimaryKey>
{
    /// <summary>
    /// Copies the supplied parts. Up to four parts are held inline. A wider key owns
    /// one array which a caller can reuse by keeping the key.
    /// </summary>
    /// <exception cref="ArgumentException">Fewer than two parts or a default part was supplied.</exception>
    public static PrimaryKey Create(params ReadOnlySpan<LatticeKeyPart> parts) =>
        throw new NotSupportedException("Composite primary keys are not implemented yet.");

    /// <summary>The number of parts, zero for the default key.</summary>
    public int Count => throw new NotSupportedException();

    /// <summary>Returns a part in its exact CLR type without numeric conversion.</summary>
    /// <param name="index">The zero-based position in the key.</param>
    /// <exception cref="ArgumentOutOfRangeException">The position is outside the key.</exception>
    /// <exception cref="InvalidCastException">The part does not have the requested type.</exception>
    public T Get<T>(int index) => throw new NotSupportedException();

    /// <summary>Compares every part in order, including its type. Two default keys are equal.</summary>
    public bool Equals(PrimaryKey other) => throw new NotSupportedException();

    /// <summary>Whether the object is a key with equal parts in the same order.</summary>
    public override bool Equals(object? obj) => throw new NotSupportedException();

    /// <summary>Hashes all parts in order, including their types and ordinal spelling.</summary>
    public override int GetHashCode() => throw new NotSupportedException();
}
