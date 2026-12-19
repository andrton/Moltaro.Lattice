using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Moltaro.Lattice;

/// <summary>
/// Identifies one write in one database history. A batch has one ID. Every ordinary
/// submission gets a fresh ID, even when the request is identical to an earlier one.
/// </summary>
/// <remarks>
/// Use <see cref="ILatticeDatabase.GetOperationStatusAsync"/> to resolve a lost reply.
/// To repeat the request, keep its original inputs as well and pass the ID as
/// <c>repeatOf</c> to the overload of the same write. IDs have no order and cannot
/// establish which writes a node has applied.
/// </remarks>
public readonly struct LatticeOperationId : IEquatable<LatticeOperationId>
{
    internal LatticeOperationId(ulong history, long generation, Guid value)
    {
        History = history;
        Generation = generation;
        Value = value;
    }

    internal ulong History { get; }

    /// <summary>
    /// The admission generation of the master that issued this ID.
    /// </summary>
    /// <remarks>
    /// The number has no order relative to positions and cannot tell which writes a node
    /// has applied. A storage provider stores it beside the receipt of the operation, so
    /// that it can remove receipts by generation
    /// (<see cref="ILatticePersistenceSession.RemoveReceiptsAsync"/>).
    /// </remarks>
    public long Generation { get; }

    internal Guid Value { get; }

    /// <summary>
    /// Whether this value has the form of an operation ID. The default value is invalid.
    /// A valid ID may already have expired.
    /// </summary>
    public bool IsValid => History != 0 && Generation > 0 && Value != Guid.Empty;

    // The ID a repeat submits, checked at the call of every repeatOf overload: below them the default
    // value means an ordinary new write.
    internal static LatticeOperationId ForRepeat(LatticeOperationId repeatOf) =>
        repeatOf.IsValid ? repeatOf : throw new ArgumentException("The default value is not an operation ID.", nameof(repeatOf));

    /// <summary>
    /// Reads an ID written by <see cref="ToString"/>. Returns false and the default
    /// value if the text is missing or malformed.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out LatticeOperationId operationId)
    {
        operationId = default;
        // Integer parsing accepts trailing NULs, which would let a shorter field alias an ID.
        if (text is not { Length: 66 } || text[16] != '-' || text[33] != '-' || text.Contains('\0')
            || !ulong.TryParse(text.AsSpan(0, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var history)
            || !long.TryParse(text.AsSpan(17, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var generation)
            || !Guid.TryParseExact(text.AsSpan(34), "N", out var value))
        {
            return false;
        }

        var parsed = new LatticeOperationId(history, generation, value);
        if (!parsed.IsValid)
        {
            return false;
        }

        operationId = parsed;
        return true;
    }

    /// <summary>Reads an ID written by <see cref="ToString"/>.</summary>
    /// <exception cref="FormatException">The text is not an operation ID.</exception>
    public static LatticeOperationId Parse(string text) =>
        TryParse(text, out var operationId) ? operationId : throw new FormatException("The text is not a Lattice operation ID.");

    /// <summary>Returns the ID as text for storage or transport, or an empty string for the default value.</summary>
    public override string ToString() => IsValid ? $"{History:x16}-{Generation:x16}-{Value:N}" : "";

    /// <inheritdoc />
    public bool Equals(LatticeOperationId other) =>
        History == other.History && Generation == other.Generation && Value == other.Value;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is LatticeOperationId other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(History, Generation, Value);

    /// <summary>Whether the two values identify the same operation.</summary>
    public static bool operator ==(LatticeOperationId left, LatticeOperationId right) => left.Equals(right);

    /// <summary>Whether the two IDs differ.</summary>
    public static bool operator !=(LatticeOperationId left, LatticeOperationId right) => !left.Equals(right);
}
