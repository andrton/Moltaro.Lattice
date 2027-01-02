using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.Counting.Probes;

// The schema of the probes of a count: a text that several entities have, one that one entity has, and words of which an entity
// has many, beside what the nodes of a reload need (ReloadSchema). Every text is ASCII, and every second or third is longer than an
// entry of an index holds itself.
internal static class CountedSchema
{
    public const string EntityType = "Counted";

    public const int Kinds = 3;

    public static readonly string[] Places = [.. Enumerable.Range(0, 24).Select(place => Padded($"row {place / 8} bay {place:D2} ", place % 2 == 1))];

    public static readonly string[] Words = [.. Enumerable.Range(0, 30).Select(word => Padded($"word {word / 10} {word:D2} ", word % 3 == 2))];

    public static LatticeSchema Schema { get; } = ReloadSchema.With($$"""
        {
          "Id": 3, "Name": "{{EntityType}}",
          "Fields": [
            { "Id": 1, "Name": "Key", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
            { "Id": 2, "Name": "Version", "Type": "Int32" },
            { "Id": 3, "Name": "Kind", "Type": "Int32" },
            { "Id": 4, "Name": "Place", "Type": "String" },
            { "Id": 5, "Name": "Code", "Type": "String", "Nullable": true },
            { "Id": 6, "Name": "Words", "Type": "List", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } }
          ],
          "PrimaryKey": [1],
          "Indexes": [
            { "Id": 1, "Name": "ByPlace", "Fields": [4] },
            { "Id": 2, "Name": "ByKindAndPlace", "Fields": [3, 4] },
            { "Id": 3, "Name": "ByCode", "Fields": [5], "Unique": true },
            { "Id": 4, "Name": "ByWord", "Fields": [[6, "Element"]] },
            { "Id": 5, "Name": "ByKindAndWord", "Fields": [3, [6, "Element"]] }
          ]
        }
        """);

    // The key of an entity, in one of two spellings that are equal; every fifth is long.
    public static string KeyOf(int id, int spelling) => Spelled(Padded($"entity {id:D5} ", id % 5 == 0), spelling);

    public static string CodeOf(int writer, int number) => Padded($"code {writer} {number:D3} ", number % 2 == 1);

    public static string Spelled(string text, int spelling) => spelling % 2 == 0 ? text : text.ToUpperInvariant();

    private static string Padded(string text, bool isLong) => text.PadRight(isLong ? 90 : text.Length + 1, 'x');
}
