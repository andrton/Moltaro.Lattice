using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// One fixed model lets the same lookup include two to five parts, with and without
// text. Rank is outside every identity and can move a row during an index walk.
internal sealed class CompositeRow
{
    public long Number { get; set; } = 1;

    public string Name { get; set; } = "South";

    public int Sequence { get; set; } = 2;

    public Guid Owner { get; set; }

    public byte Code { get; set; } = 3;

    public int Rank { get; set; }

    public Guid Region { get; set; }

    public static LatticeSchema Schema(string ids = "1,2,3,4,5", string encoding = "Utf8") => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "{{encoding}}",
          "EntityTypes": [
            {
              "Id": 1, "Name": "Row", "ClrType": "{{typeof(CompositeRow).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Number", "Type": "Int64" },
                { "Id": 2, "Name": "Name", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                { "Id": 3, "Name": "Sequence", "Type": "Int32" },
                { "Id": 4, "Name": "Owner", "Type": "Guid" },
                { "Id": 5, "Name": "Code", "Type": "UInt8" },
                { "Id": 6, "Name": "Rank", "Type": "Int32" },
                { "Id": 7, "Name": "Region", "Type": "Guid" }
              ], "PrimaryKey": [{{ids}}],
              "Indexes": [ { "Id": 1, "Name": "ByRank", "Fields": [6] } ]
            },
            {
              "Id": 2, "Name": "Source",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Target", "Type": "Reference", "EntityType": "Row" }
              ], "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ById", "Fields": [1] },
                { "Id": 2, "Name": "ByTarget", "Fields": [2] }
              ]
            }
          ]
        }
        """);
}
