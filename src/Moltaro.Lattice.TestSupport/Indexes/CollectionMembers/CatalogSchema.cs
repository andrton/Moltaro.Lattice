using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// The catalog of products that the contract of an index over members describes: one index over a Set, one of them without
// case, two over the owned values of a List, the first with a field of the product before them, and one over a Map.
internal static class CatalogSchema
{
    public static LatticeSchema Schema { get; } = Of("Utf8");

    public static LatticeSchema Of(string encoding) => LatticeSchema.Compile($$"""
        {
          "StringEncoding": "{{encoding}}",
          "OwnedTypes": [
            {
              "Id": 1, "Name": "Characteristic", "ClrType": "{{typeof(Characteristic).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Feature", "Type": "Int32" },
                { "Id": 2, "Name": "Number", "Type": "Decimal", "Nullable": true },
                { "Id": 3, "Name": "Text", "Type": "String", "Nullable": true }
              ]
            }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Product", "ClrType": "{{typeof(Product).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Kind", "Type": "String" },
                { "Id": 3, "Name": "Barcodes", "Type": "Set", "Element": { "Type": "String" } },
                { "Id": 4, "Name": "Words", "Type": "Set", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } },
                { "Id": 5, "Name": "Characteristics", "Type": "List", "Element": { "Type": "Owned", "OwnedType": "Characteristic" } },
                { "Id": 6, "Name": "Prices", "Type": "Map", "Key": { "Type": "String" }, "Value": { "Type": "Decimal" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByBarcode", "Fields": [[3, "Element"]] },
                { "Id": 2, "Name": "ByWord", "Fields": [[4, "Element"]] },
                { "Id": 3, "Name": "ByKindAndNumber", "Fields": [2, [5, "Element", 1], [5, "Element", 2]] },
                { "Id": 4, "Name": "ByText", "Fields": [[5, "Element", 1], [5, "Element", 3]] },
                { "Id": 5, "Name": "ByPrice", "Fields": [[6, "Key"], [6, "Value"]] }
              ]
            }
          ]
        }
        """);
}
