namespace Moltaro.Lattice.Tests.Indexes.ValueSets;

// A shipment from a depot, which is known by its name and a number, so its Reference is composite. ByDepot is the index
// of the nullable Reference.
internal sealed class Shipment
{
    public long Id { get; set; }

    public PrimaryKey? Depot { get; set; }

    public static LatticeSchema Schema(string encoding) => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "{{encoding}}",
          "EntityTypes": [
            {
              "Id": 1, "Name": "Shipment", "ClrType": "{{typeof(Shipment).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Depot", "Type": "Reference", "EntityType": "Depot", "Nullable": true }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByDepot", "Fields": [2] } ]
            },
            {
              "Id": 2, "Name": "Depot",
              "Fields": [ { "Id": 1, "Name": "Name", "Type": "String" }, { "Id": 2, "Name": "Number", "Type": "Int32" } ],
              "PrimaryKey": [1, 2]
            }
          ]
        }
        """);
}
