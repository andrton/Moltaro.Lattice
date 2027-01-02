namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// The letters of the texts of BeginningsProbes, each with its simple uppercase mapping, copied by hand from the Unicode
// character database: the probe compares texts letter by letter with these and asks no case table of Lattice or of .NET.
internal static class Letters
{
    private static readonly (string Letter, string Upper)[] Table =
    [
        ("a", "A"), ("A", "A"), ("i", "I"), ("I", "I"), ("\u0131", "I"), ("\u0130", "\u0130"),
        ("s", "S"), ("S", "S"), ("\u017F", "S"), ("\u00DF", "\u00DF"), ("\u1E9E", "\u1E9E"),
        ("k", "K"), ("K", "K"), ("\u212A", "\u212A"), ("\u2C65", "\u023A"), ("\u023A", "\u023A"),
        ("\u03C3", "\u03A3"), ("\u03C2", "\u03A3"), ("\u03A3", "\u03A3"), ("\u00B5", "\u039C"), ("\u03BC", "\u039C"),
        ("\u01C6", "\u01C4"), ("\u01C5", "\u01C4"), ("\u01C4", "\u01C4"), ("\u0345", "\u0399"),
        ("\U00010428", "\U00010400"), ("\U00010400", "\U00010400"), ("\U0001F600", "\U0001F600"), ("\U0001F601", "\U0001F601"),
        ("\0", "\0"), (" ", " "), ("\uE000", "\uE000"), ("\uFFFD", "\uFFFD"), ("\uFFFE", "\uFFFE"), ("\uFFFF", "\uFFFF"), ("\U0010FFFF", "\U0010FFFF"),
    ];

    // Of each letter, the first one with the same uppercase form, which stands for all that are equal without case.
    private static readonly byte[] Classes = [.. Table.Select(entry => (byte)Array.FindIndex(Table, other => other.Upper == entry.Upper))];

    public static int Count => Table.Length;

    public static string TextOf(byte letter) => Table[letter].Letter;

    public static string UpperOf(byte letter) => Table[letter].Upper;

    public static byte ClassOf(byte letter) => Classes[letter];

    public static byte[] EqualTo(byte letter) => [.. Enumerable.Range(0, Count).Select(other => (byte)other).Where(other => Classes[other] == Classes[letter])];
}
