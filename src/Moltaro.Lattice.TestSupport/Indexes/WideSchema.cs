using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.TestSupport.Indexes;

// The entity type Wide, bound to the class Wide: Id, the key, and six nullable fields, A and E an Int32, C an Int64,
// B, D and F a String. ByFour covers A to D, ByFive A to E, BySix A to F. Rows holds every combination of two
// values and a null in each field, once.
internal static class WideSchema
{
    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Wide", "ClrType": "{{typeof(Wide).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "A", "Type": "Int32", "Nullable": true },
                { "Id": 3, "Name": "B", "Type": "String", "Nullable": true },
                { "Id": 4, "Name": "C", "Type": "Int64", "Nullable": true },
                { "Id": 5, "Name": "D", "Type": "String", "Nullable": true },
                { "Id": 6, "Name": "E", "Type": "Int32", "Nullable": true },
                { "Id": 7, "Name": "F", "Type": "String", "Nullable": true }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByFour", "Fields": [2, 3, 4, 5] },
                { "Id": 2, "Name": "ByFive", "Fields": [2, 3, 4, 5, 6] },
                { "Id": 3, "Name": "BySix", "Fields": [2, 3, 4, 5, 6, 7] }
              ]
            }
          ]
        }
        """);

    public static IReadOnlyList<Wide> Rows { get; } = Generate();

    public static async Task InsertAsync(ILatticeDatabase database, IEnumerable<Wide> rows)
    {
        foreach (var row in rows)
        {
            await database.Set<Wide>().InsertAsync(row);
        }
    }

    // The key of the values given, from A on: the first of them given to Equal, as many as inEqual says, 1 or 4, and
    // the others to ThenEqual.
    public static IndexKey Key(IReadOnlyList<object?> values, int inEqual)
    {
        var key = inEqual == 1
            ? IndexKey.Equal((int?)values[0])
            : IndexKey.Equal((int?)values[0], (string?)values[1], (long?)values[2], (string?)values[3]);

        for (var place = inEqual; place < values.Count; place++)
        {
            key = place switch
            {
                2 => key.ThenEqual((long?)values[place]),
                4 => key.ThenEqual((int?)values[place]),
                _ => key.ThenEqual((string?)values[place]),
            };
        }

        return key;
    }

    private static List<Wide> Generate()
    {
        int?[] numbers = [2, null, 1];
        string?[] texts = ["b", null, "a"];

        var rows =
            from a in numbers
            from b in texts
            from c in numbers
            from d in texts
            from e in numbers
            from f in texts
            select new Wide { A = a, B = b, C = c, D = d, E = e, F = f };

        return [.. rows.Select((row, place) =>
        {
            row.Id = place + 1;

            return row;
        })];
    }
}
