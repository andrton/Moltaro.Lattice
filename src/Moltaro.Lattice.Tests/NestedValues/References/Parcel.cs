namespace Moltaro.Lattice.Tests.NestedValues.References;

internal sealed class Parcel
{
    public int Id { get; set; }

    public PrimaryKey Required { get; set; }

    public PrimaryKey? Optional { get; set; }

    public Route? Route { get; set; }

    public List<PrimaryKey?> Stops { get; set; } = [];

    public Dictionary<PrimaryKey, PrimaryKey?> Transfers { get; set; } = [];

    public HashSet<PrimaryKey?> Seen { get; set; } = [];

    public PrimaryKey?[] Grid { get; set; } = [];

    public static LatticeSchema Schema(string encoding = "Utf8", string storage = "Dictionary") => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "{{encoding}}",
          "OwnedTypes": [
            {
              "Id": 1, "Name": "Route", "ClrType": "{{typeof(Route).FullName}}",
              "Fields": [ { "Id": 1, "Name": "Destination", "Type": "Reference", "EntityType": "Place" } ]
            }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Parcel", "ClrType": "{{typeof(Parcel).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int32" },
                { "Id": 2, "Name": "Required", "Type": "Reference", "EntityType": "Place" },
                { "Id": 3, "Name": "Optional", "Type": "Reference", "EntityType": "Place", "Nullable": true },
                { "Id": 4, "Name": "Route", "Type": "Owned", "OwnedType": "Route", "Nullable": true },
                { "Id": 5, "Name": "Stops", "Type": "List", "Element": { "Type": "Reference", "EntityType": "Place", "Nullable": true } },
                { "Id": 6, "Name": "Transfers", "Type": "Map", "Key": { "Type": "Reference", "EntityType": "Place" },
                  "Value": { "Type": "Reference", "EntityType": "Place", "Nullable": true } },
                { "Id": 7, "Name": "Seen", "Type": "Set", "Element": { "Type": "Reference", "EntityType": "Place", "Nullable": true } },
                { "Id": 8, "Name": "Grid", "Type": "List", "Element": { "Type": "Reference", "EntityType": "Point", "Nullable": true } }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByPlace", "Fields": [2,1] },
                { "Id": 2, "Name": "ByOptional", "Fields": [3], "Unique": true },
                { "Id": 3, "Name": "ByRoute", "Fields": [[4,1]] }
              ]
            },
            {
              "Id": 2, "Name": "Place",
              "Fields": [
                { "Id": 3, "Name": "Name", "Type": "String", "Comparison": "OrdinalIgnoreCase", "StringStorage": "{{storage}}" },
                { "Id": 1, "Name": "Number", "Type": "Int16" },
                { "Id": 4, "Name": "Owner", "Type": "Guid" },
                { "Id": 2, "Name": "Code", "Type": "String" },
                { "Id": 5, "Name": "Unit", "Type": "UInt64" }
              ], "PrimaryKey": [1,3,4,2,5]
            },
            {
              "Id": 3, "Name": "Point",
              "Fields": [ { "Id": 1, "Name": "X", "Type": "Int64" }, { "Id": 2, "Name": "Y", "Type": "UInt8" } ],
              "PrimaryKey": [1,2]
            }
          ]
        }
        """);
}
