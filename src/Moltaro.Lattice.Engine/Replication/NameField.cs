using System.Text;

namespace Moltaro.Lattice.Replication;

// The name of a database (LatticeDatabaseOptions.DatabaseName) as a Hello, a HelloReply and the catalog of a
// Durable store hold it: one byte with its length, then 63 bytes, the name in ASCII and zeros after it. Whether
// the name keeps the rule is for the reader to check (LatticeDatabaseOptions.IsDatabaseName).
internal static class NameField
{
    public const int Size = 64;

    // Writes a name that LatticeDatabaseOptions.Validate accepted.
    public static void Write(Span<byte> field, string name)
    {
        field = field[..Size];
        field.Clear();
        field[0] = (byte)name.Length;
        Encoding.ASCII.GetBytes(name, field[1..]);
    }

    // The name the field holds, or null when the field does not have the form of one: a length above 63, or a
    // byte after the name that is not zero.
    public static string? Read(ReadOnlySpan<byte> field)
    {
        var length = field[0];

        if (length >= Size || field[(1 + length)..Size].ContainsAnyExcept((byte)0))
        {
            return null;
        }

        return Encoding.ASCII.GetString(field.Slice(1, length));
    }
}
