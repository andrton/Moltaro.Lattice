using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The text of the String variant: a .NET string, compared ordinally.
internal sealed class StringForm : ITextForm<string>
{
    public static string Empty => "";

    // The string itself: a string never changes, so the reference keeps the instance it was given.
    public static string From(string text) => text;

    public static string ToText(string text) => text;

    public static int Compare(string left, string right) => string.CompareOrdinal(left, right);

    public static bool Equal(string left, string right) => string.Equals(left, right, StringComparison.Ordinal);

    public static int Hash(string text) => string.GetHashCode(text, StringComparison.Ordinal);

    public static long Bytes(string text) => RuntimeLayout.StringBytes(text.Length);
}
