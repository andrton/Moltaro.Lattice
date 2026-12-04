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

    // A string on a 64-bit runtime is an object header and a method table, its length of 4 bytes and its
    // characters of 2 bytes each with a terminating one, rounded up to 8 bytes.
    public static long Bytes(string text) => (2L * IntPtr.Size + sizeof(int) + 2L * (text.Length + 1) + IntPtr.Size - 1) / IntPtr.Size * IntPtr.Size;
}
