using System.Text;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Options;

// The names of the tests of LatticeDatabaseOptions.DatabaseName beside TestOptions.DatabaseName; the field that
// holds a name in a Hello, a HelloReply and the catalog of a Durable store, made apart from the engine; and how a
// message is seen to name two names.
internal static class DatabaseNames
{
    // The field of a name: one byte with its length, then 63 bytes, the name in ASCII and zeros after it.
    public const int FieldSize = 64;

    // The database a test sets beside the one of TestOptions.DatabaseName.
    public const string Other = "billing";

    // A name of the longest length the rule admits, 63 characters, that ends in the character given.
    public static string Longest(char last) => new string('a', 62) + last;

    public static byte[] Field(string name)
    {
        var field = new byte[FieldSize];

        field[0] = (byte)name.Length;
        Encoding.ASCII.GetBytes(name, field.AsSpan(1));
        return field;
    }

    // A field outside the rule, in one of four forms: two have the form of a field and hold a name the rule
    // refuses, and two do not have it at all.
    public static byte[] FieldOutsideTheRule(string form)
    {
        switch (form)
        {
            case "a name of length zero":
                return Field("");

            case "a name that breaks the rule":
                return Field("Orders");

            case "a length of 64":
                var tooLong = Field(Longest('a'));
                tooLong[0] = 64;
                return tooLong;

            case "a byte after the name that is not zero":
                var followed = Field("orders");
                followed[1 + "orders".Length] = (byte)'x';
                return followed;

            default:
                throw new ArgumentOutOfRangeException(nameof(form), form, "No such form.");
        }
    }

    // The message names both: each name is in it, also where one of them is the start of the other.
    public static void ExpectBoth(string message, string first, string second)
    {
        var (longer, shorter) = first.Length >= second.Length ? (first, second) : (second, first);

        Assert.Contains(longer, message, StringComparison.Ordinal);
        Assert.Contains(shorter, message.Replace(longer, "", StringComparison.Ordinal), StringComparison.Ordinal);
    }
}
