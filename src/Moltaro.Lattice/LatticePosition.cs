using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Moltaro.Lattice;

/// <summary>
/// A point in the life of a database: one database history and everything the master had
/// published in it up to that point. A node that has applied a position has applied all
/// writes before it as well.
/// </summary>
/// <remarks>
/// <para>
/// Every successful write returns the position its result is based on. Waiting for that
/// position with <see cref="ILatticeDatabase.WaitForPositionAsync"/> before a later request makes the
/// node that serves the request apply at least that much before it reads. This gives
/// read-your-writes across requests, whichever node receives them.
/// </para>
/// <para>
/// A position is not a time, not a revision of an entity and not an identifier of a write.
/// It is opaque: positions are ordered only within one history, and a position of another
/// history is rejected, never compared. Use <see cref="ToString"/> and
/// <see cref="TryParse"/> to carry a position between processes.
/// </para>
/// <para>
/// A position stays valid when a Durable master is restarted. When the store fails over to a
/// standby that had not received the last writes, the next master writes other data in their
/// place. The position of a lost write is never taken for that data: a wait for it fails on a
/// node that holds the new data. Positions from before the loss stay valid. For this a position
/// also names its leadership: the time one master holds a Durable store, from its open to its
/// close.
/// </para>
/// <para>
/// A store remembers the last 1,000 leaderships that wrote something, the current one among them.
/// A master refuses a position of an older one as well, though its write is there.
/// </para>
/// <para>
/// The default value is not a position of any database; use a nullable
/// <see cref="LatticePosition"/> to express "no position".
/// </para>
/// </remarks>
public readonly struct LatticePosition : IEquatable<LatticePosition>
{
    // The history, the leadership and the sequence, each in this many hexadecimal digits, with a hyphen between them.
    private const int PartLength = 16;
    private const int TextLength = (3 * PartLength) + 2;

    internal LatticePosition(ulong history, long leadership, ulong sequence)
    {
        History = history;
        Leadership = leadership;
        Sequence = sequence;
    }

    /// <summary>
    /// Whether this is a position of some database. <see langword="false"/> only for the
    /// default value.
    /// </summary>
    public bool IsValid => History != 0;

    // Identity of the database history. Never zero for a real position.
    internal ulong History { get; }

    // Number of the leadership that wrote the sequence (LatticePersistenceLeadership). Zero is what lies before the
    // first leadership kept: every position of a MemoryOnly master, and the empty database of a store.
    internal long Leadership { get; }

    // Number of the last transaction included, within the history. Zero is the empty database.
    internal ulong Sequence { get; }

    /// <summary>
    /// Reads a position written by <see cref="ToString"/>, whole. A text that was cut or padded is
    /// refused: without its last digits it would name an earlier position, and a wait for that one
    /// succeeds too soon.
    /// </summary>
    /// <param name="text">The text form of a position.</param>
    /// <param name="position">The position, when the text is valid.</param>
    /// <returns><see langword="true"/> when the text is a position.</returns>
    public static bool TryParse([NotNullWhen(true)] string? text, out LatticePosition position)
    {
        position = default;
        if (text is null
            || text.Length != TextLength
            || !TryParsePart(text, 0, out var history)
            || text[PartLength] != '-'
            || !TryParsePart(text, PartLength + 1, out var leadership)
            || text[(2 * PartLength) + 1] != '-'
            || !TryParsePart(text, 2 * (PartLength + 1), out var sequence)
            || history == 0
            || leadership > long.MaxValue)
        {
            return false;
        }

        position = new LatticePosition(history, (long)leadership, sequence);
        return true;
    }

    /// <summary>Reads a position written by <see cref="ToString"/>.</summary>
    /// <param name="text">The text form of a position.</param>
    /// <exception cref="FormatException">The text is not a position.</exception>
    public static LatticePosition Parse(string text) =>
        TryParse(text, out var position) ? position : throw new FormatException("The text is not a Lattice position.");

    /// <inheritdoc />
    public bool Equals(LatticePosition other) =>
        History == other.History && Leadership == other.Leadership && Sequence == other.Sequence;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is LatticePosition other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(History, Leadership, Sequence);

    /// <summary>
    /// Returns the text form of the position, suitable for a header, a cookie, a message or a
    /// column. It always has 50 characters, all of them ASCII. <see cref="TryParse"/> reads it
    /// back. Empty for the default value.
    /// </summary>
    public override string ToString() => IsValid ? $"{History:x16}-{Leadership:x16}-{Sequence:x16}" : "";

    /// <summary>Tests whether two values are the same position of the same history and leadership.</summary>
    public static bool operator ==(LatticePosition left, LatticePosition right) => left.Equals(right);

    /// <summary>Tests whether two values differ in history, in leadership or in position.</summary>
    public static bool operator !=(LatticePosition left, LatticePosition right) => !left.Equals(right);

    private static bool TryParsePart(string text, int start, out ulong part) =>
        ulong.TryParse(text.AsSpan(start, PartLength), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out part);
}
