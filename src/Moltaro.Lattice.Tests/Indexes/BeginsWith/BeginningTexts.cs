using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;
using Moltaro.Lattice.TestSupport.Text;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith;

// The beginnings a test asks for, and for each of them the texts that stand beside it in an index: shorter by a character, equal,
// longer by a small one and by the greatest ones, and one that lies after all of these and does not begin with it.
internal static class BeginningTexts
{
    // An entry stops holding a text itself above 64 bytes, and a step stops comparing it as bytes at once above 256. A
    // character of two and of three bytes stands across each of these places, or the texts end there.
    private static readonly int[] Lengths = [32, 33, 62, 63, 64, 65, 128, 129, 254, 255, 256, 257];

    private static readonly string[] Short =
    [
        "a", "ab", "K", "\u212A", "ß", "ss", "ı", "ſ", "\u2C65", "\uE000", "\uFFFD", "\uFFFF", "a\uFFFF", "\U0001F600", "\U0010FFFF", "a\U0010FFFF",
    ];

    // A text of this length lies in several chunks.
    private static readonly string Large = new('c', 70_000);

    private static readonly string[] Middle = [.. Lengths.SelectMany(length => new[] { new string('m', length), new string('m', length - 1) + '\u2C65' })];

    // The empty one, every text above, and of the large text a few characters of it, all but one, the whole and more than there is.
    public static IReadOnlyList<string> Beginnings { get; } = ["", .. Short, .. Middle, Large[..300], Large[1..], Large, Large + "cc"];

    public static IReadOnlyList<string> Texts { get; } = [.. Short.Concat(Middle).SelectMany(Around).Distinct()];

    public static IReadOnlyList<string> LargeTexts { get; } = [Large[1..], Large, Large + "\uFFFF", Large[1..] + 'd'];

    // The field, its values spelled by the rule of a comparison without case alone: what .NET takes for the other case of a
    // letter is not always equal to it.
    public static EveryField Of(EveryField field) =>
        field.Order == IndexModel.WithoutCase ? field with { Respell = (value, random) => random.Next(2) == 0 ? CaseRule.ToUpper((string)value) : value } : field;

    private static IEnumerable<string> Around(string text)
    {
        var shorter = text[..^(text.Length > 1 && char.IsLowSurrogate(text[^1]) ? 2 : 1)];

        return [shorter, text, text + "a", text + "\uFFFF", text + "\U0010FFFF", CaseRule.ToUpper(text) + "é", shorter + "\uFFFE"];
    }
}
