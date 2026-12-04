using System.Text;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Reference;

// The text of the Utf8 variant: a byte array of UTF-8, compared by an ordinal comparison of its bytes.
internal sealed class Utf8Form : ITextForm<byte[]>
{
    public static byte[] Empty => [];

    public static byte[] From(string text) => Encoding.UTF8.GetBytes(text);

    public static string ToText(byte[] text) => Encoding.UTF8.GetString(text);

    public static int Compare(byte[] left, byte[] right) => left.AsSpan().SequenceCompareTo(right);

    public static bool Equal(byte[] left, byte[] right) => left.AsSpan().SequenceEqual(right);

    public static int Hash(byte[] text)
    {
        var hash = new HashCode();
        hash.AddBytes(text);

        return hash.ToHashCode();
    }

    public static long Bytes(byte[] text) => RuntimeLayout.ArrayBytes(typeof(byte), text.Length);
}
