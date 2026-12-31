using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// An item of the searches with conditions, the one at each place from 0 to Count. A value of Small has 1,000 items, of
// which one in 2, 10 and 100 has each value of Half, Tenth and Hundredth. A value of Large has 10,000, of which ten have
// each value of Thousandth. Single is the place itself. Every field but the key has an index of its name.
internal sealed class SelectiveItem
{
    public const int Count = 100_000;

    // The different values of Small and of Large.
    public const int Smalls = 100;

    public const int Larges = 10;

    // The index over Large and Thousandth.
    public const string Composite = "ByLargeAndThousandth";

    public long Id { get; set; }

    public long Small { get; set; }

    public long Half { get; set; }

    public long Tenth { get; set; }

    public long Hundredth { get; set; }

    public long Large { get; set; }

    public long Thousandth { get; set; }

    public long Single { get; set; }

    public static SelectiveItem At(int place) => new()
    {
        Id = place + 1,
        Small = place % Smalls,
        Half = place / Smalls % 2,
        Tenth = place / Smalls % 10,
        Hundredth = place / Smalls % 100,
        Large = place % Larges,
        Thousandth = place / Larges % 1_000,
        Single = place,
    };

    public static LatticeSchema Schema() => LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "SelectiveItem", "ClrType": "{{typeof(SelectiveItem).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Small", "Type": "Int64" },
                { "Id": 3, "Name": "Half", "Type": "Int64" },
                { "Id": 4, "Name": "Tenth", "Type": "Int64" },
                { "Id": 5, "Name": "Hundredth", "Type": "Int64" },
                { "Id": 6, "Name": "Large", "Type": "Int64" },
                { "Id": 7, "Name": "Thousandth", "Type": "Int64" },
                { "Id": 8, "Name": "Single", "Type": "Int64" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "Small", "Fields": [2] },
                { "Id": 2, "Name": "Half", "Fields": [3] },
                { "Id": 3, "Name": "Tenth", "Fields": [4] },
                { "Id": 4, "Name": "Hundredth", "Fields": [5] },
                { "Id": 5, "Name": "Large", "Fields": [6] },
                { "Id": 6, "Name": "Thousandth", "Fields": [7] },
                { "Id": 7, "Name": "Single", "Fields": [8] },
                { "Id": 8, "Name": "{{Composite}}", "Fields": [6, 7] }
              ]
            }
          ]
        }
        """);
}
