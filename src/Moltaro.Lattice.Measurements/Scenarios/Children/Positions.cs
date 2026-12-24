using System.Globalization;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The history and the sequence of a position, which the contract keeps internal, from its text: the history,
// the leadership and the sequence in 16 hexadecimal digits each, a hyphen between them (LatticePosition.ToString);
// and a position of a MemoryOnly master, whose leadership is 0, from that text. For scenarios that wait for
// positions a database has not reached yet.
internal static class Positions
{
    public static ulong HistoryOf(LatticePosition position)
    {
        var text = position.ToString();

        return ulong.Parse(text.AsSpan(0, text.IndexOf('-', StringComparison.Ordinal)), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    public static ulong SequenceOf(LatticePosition position)
    {
        var text = position.ToString();

        return ulong.Parse(text.AsSpan(text.LastIndexOf('-') + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    public static LatticePosition Of(ulong history, ulong sequence) =>
        LatticePosition.Parse(string.Create(CultureInfo.InvariantCulture, $"{history:x16}-{0:x16}-{sequence:x16}"));
}
