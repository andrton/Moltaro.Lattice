namespace Moltaro.Lattice.Tests.Keys;

internal sealed class Stock
{
    public short Number { get; set; } = 7;

    public string Zone { get; set; } = "South";

    public string Code { get; set; } = "A";

    public int Rank { get; set; }

    public string? Label { get; set; }

    public LatticeRecord Record(ILatticeSet records) => new(records.EntityType)
    {
        ["Zone"] = Zone,
        ["Number"] = Number,
        ["Code"] = Code,
        ["Rank"] = Rank,
        ["Label"] = Label,
    };

    public static LatticeSchema Schema(string encoding = "Utf8", string storage = "Plain") => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "{{encoding}}",
          "EntityTypes": [
            {
              "Id": 2, "Name": "Stock", "ClrType": "{{typeof(Stock).FullName}}",
              "Fields": [
                { "Id": 2, "Name": "Number", "Type": "Int16" },
                { "Id": 7, "Name": "Zone", "Type": "String", "Comparison": "OrdinalIgnoreCase", "StringStorage": "{{storage}}" },
                { "Id": 4, "Name": "Code", "Type": "String" },
                { "Id": 8, "Name": "Rank", "Type": "Int32" },
                { "Id": 9, "Name": "Label", "Type": "String", "Nullable": true }
              ],
              "PrimaryKey": [7, 2, 4],
              "Indexes": [
                { "Id": 10, "Name": "ByRank", "Fields": [8] },
                { "Id": 6, "Name": "ByLabel", "Fields": [9], "Unique": true }
              ]
            },
            {
              "Id": 5, "Name": "Bin",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "UInt16" },
                { "Id": 2, "Name": "Name", "Type": "String" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 6, "Name": "ByName", "Fields": [2], "Unique": true } ]
            }
          ]
        }
        """);
}
