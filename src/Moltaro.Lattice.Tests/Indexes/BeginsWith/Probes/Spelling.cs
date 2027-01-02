using System.Text;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// A text as the letters it was made of (Letters). Whether it begins with another one is told from the letters of both, one by
// one, and the order of two from their UTF-16 code units, in uppercase where the field ignores case.
internal sealed class Spelling
{
    private readonly byte[] _letters;

    private readonly byte[] _classes;

    private readonly string _upper;

    public Spelling(ReadOnlySpan<byte> letters)
    {
        var (text, upper) = (new StringBuilder(), new StringBuilder());

        _letters = letters.ToArray();
        _classes = [.. _letters.Select(Letters.ClassOf)];

        foreach (var letter in _letters)
        {
            text.Append(Letters.TextOf(letter));
            upper.Append(Letters.UpperOf(letter));
        }

        Text = text.ToString();
        _upper = upper.ToString();
    }

    public string Text { get; }

    public ReadOnlySpan<byte> Places => _letters;

    public bool BeginsWith(Spelling beginning, bool ignoresCase) =>
        ignoresCase ? _classes.AsSpan().StartsWith(beginning._classes) : _letters.AsSpan().StartsWith(beginning._letters);

    public int Compare(Spelling other, bool ignoresCase) =>
        ignoresCase ? string.CompareOrdinal(_upper, other._upper) : string.CompareOrdinal(Text, other.Text);

    public override string ToString() => Text.Length <= 24
        ? $"\"{Escaped(Text)}\""
        : $"\"{Escaped(Text[..12])}...{Escaped(Text[^8..])}\" of {_letters.Length} letters, {Encoding.UTF8.GetByteCount(Text)} bytes, {Text.Length} units";

    private static string Escaped(string text) =>
        string.Concat(text.Select(unit => unit is >= ' ' and <= '~' ? unit.ToString() : $"\\u{(int)unit:X4}"));
}
