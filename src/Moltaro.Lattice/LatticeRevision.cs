using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Moltaro.Lattice;

/// <summary>
/// An opaque token identifying one state of a stored entity, including everything the
/// entity owns. Every committed change of the entity produces a new revision.
/// </summary>
/// <remarks>
/// <para>
/// A revision identifies one state of one entity. Two revisions of the same entity can be
/// compared for equality, and nothing else may be concluded from a revision: it has no
/// order, it cannot be turned into a position, and the revision of one entity means
/// nothing for another.
/// </para>
/// <para>
/// A revision is read together with an entity and can be required by a later write to
/// detect intervening changes. It has no numerical meaning. A token never matches another
/// entity, an entity recreated under the same key or another database history. After a failover
/// of the store lost writes, a token of a lost state no longer matches either. Only a state that
/// the next master wrote at the very position of the lost write can have an equal token, by a
/// chance of 1 in 2^32. Two different tokens do not prove that the entity contents differ. The
/// default value matches no stored entity.
/// </para>
/// <para>
/// The text of <see cref="ToString"/> is the whole revision. It is what the version field of an
/// entity type with a <c>String</c> version holds (<see cref="Schema.LatticeEntityType.Version"/>),
/// and <see cref="Parse"/> reads it back for a partial update.
/// </para>
/// </remarks>
public readonly struct LatticeRevision : IEquatable<LatticeRevision>
{
    // Two halves of sixteen hexadecimal digits each, as ToString writes them.
    private const int TextLength = 32;

    private readonly ulong _high;
    private readonly ulong _low;

    internal LatticeRevision(ulong high, ulong low)
    {
        _high = high;
        _low = low;
    }

    // The two values in the order the token holds them, for the engine, which carries an expected
    // revision to a master inside a write forwarded through a child.
    internal ulong High => _high;

    internal ulong Low => _low;

    /// <summary>
    /// Reads a revision written by <see cref="ToString"/>: exactly 32 lowercase hexadecimal digits.
    /// Any other spelling, upper case included, is not a revision the database assigned.
    /// Returns <see langword="false"/> and the default value if the text is missing or malformed.
    /// </summary>
    /// <param name="text">The text of a revision, such as the value of a <c>String</c> version field.</param>
    /// <param name="revision">The revision the text holds, when it holds one.</param>
    /// <returns><see langword="true"/> when the text is a revision.</returns>
    public static bool TryParse([NotNullWhen(true)] string? text, out LatticeRevision revision)
    {
        revision = default;
        if (text is not { Length: TextLength } || !IsLowercaseHexadecimal(text))
        {
            return false;
        }

        var high = ulong.Parse(text.AsSpan(0, TextLength / 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        var low = ulong.Parse(text.AsSpan(TextLength / 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        revision = new LatticeRevision(high, low);
        return true;
    }

    /// <summary>Reads a revision written by <see cref="ToString"/>.</summary>
    /// <param name="text">The text of a revision, such as the value of a <c>String</c> version field.</param>
    /// <returns>The revision the text holds.</returns>
    /// <exception cref="ArgumentNullException">The text is <see langword="null"/>.</exception>
    /// <exception cref="FormatException">The text is not exactly the text <see cref="ToString"/> gives.</exception>
    public static LatticeRevision Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        return TryParse(text, out var revision) ? revision : throw new FormatException("The text is not a Lattice revision.");
    }

    /// <inheritdoc />
    public bool Equals(LatticeRevision other) => _high == other._high && _low == other._low;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is LatticeRevision other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_high, _low);

    /// <summary>
    /// Returns the whole revision as 32 lowercase hexadecimal digits, which <see cref="Parse"/>
    /// reads back. A different revision never has the same text.
    /// </summary>
    public override string ToString() => string.Create(TextLength, this, static (text, revision) =>
    {
        // Formatted directly, not interpolated: the handler of an interpolated string boxes each value
        // in code the runtime has not optimized yet, which a read would pay.
        revision._high.TryFormat(text, out _, "x16", CultureInfo.InvariantCulture);
        revision._low.TryFormat(text[(TextLength / 2)..], out _, "x16", CultureInfo.InvariantCulture);
    });

    /// <summary>Tests whether two tokens identify the same entity state.</summary>
    public static bool operator ==(LatticeRevision left, LatticeRevision right) => left.Equals(right);

    /// <summary>Tests whether two tokens identify different entity states.</summary>
    public static bool operator !=(LatticeRevision left, LatticeRevision right) => !left.Equals(right);

    // Only the spelling of ToString: integer parsing alone would accept upper case, a sign, white
    // space or a NUL, so every digit is checked.
    private static bool IsLowercaseHexadecimal(string text)
    {
        foreach (var character in text)
        {
            if (!char.IsAsciiHexDigitLower(character))
            {
                return false;
            }
        }

        return true;
    }
}
