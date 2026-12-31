using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// Keyed, bound to its class: Id, the key; Number, an Int64, in ByNumber; Name, a String compared Ordinal, in ByName; Nick, a
// String compared without case, in ByNick; and six fields of three types in BySix. Every index is unique.
internal static class EveryKeySchema
{
    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "StringEncoding": "Utf8",
          "EntityTypes": [
            {
              "Id": 1, "Name": "Keyed", "ClrType": "{{typeof(Keyed).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Number", "Type": "Int64" },
                { "Id": 3, "Name": "Name", "Type": "String" },
                { "Id": 4, "Name": "Nick", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                { "Id": 5, "Name": "A", "Type": "Int32" },
                { "Id": 6, "Name": "B", "Type": "String" },
                { "Id": 7, "Name": "C", "Type": "Int64" },
                { "Id": 8, "Name": "D", "Type": "String" },
                { "Id": 9, "Name": "E", "Type": "Int32" },
                { "Id": 10, "Name": "F", "Type": "String" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByNumber", "Fields": [2], "Unique": true },
                { "Id": 2, "Name": "ByName", "Fields": [3], "Unique": true },
                { "Id": 3, "Name": "ByNick", "Fields": [4], "Unique": true },
                { "Id": 4, "Name": "BySix", "Fields": [5, 6, 7, 8, 9, 10], "Unique": true }
              ]
            }
          ]
        }
        """);

    // The names are of the length given, which decides whether the text of a key fits its scratch (SearchKey).
    public static Keyed Of(long id, int length) => new()
    {
        Id = id,
        Number = 10 * id,
        Name = NameOf(id, length),
        Nick = NameOf(id, length),
        A = 1,
        B = "b",
        C = 3,
        D = "d",
        E = 5,
        F = NameOf(id, length),
    };

    public static string NameOf(long id, int length) => $"n{id}".PadRight(length, '-');

    public sealed class Keyed
    {
        public long Id { get; set; }

        public long Number { get; set; }

        public string Name { get; set; } = "";

        public string Nick { get; set; } = "";

        public int A { get; set; }

        public string B { get; set; } = "";

        public long C { get; set; }

        public string D { get; set; } = "";

        public int E { get; set; }

        public string F { get; set; } = "";
    }
}
