using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.TestSupport.Persistence;

internal static class DurableSchema
{
    public static LatticeSchema Compile(string name = "Item", int version = 1, string quantity = "Int32") =>
        LatticeSchema.Compile($$"""
            {
              "SchemaVersion": {{version}},
              "EntityTypes": [
                {
                  "Id": 1, "Name": "{{name}}",
                  "Fields": [
                    { "Id": 1, "Name": "Warehouse", "Type": "Int32" },
                    { "Id": 2, "Name": "Product", "Type": "Int32" },
                    { "Id": 3, "Name": "Quantity", "Type": "{{quantity}}" }
                  ],
                  "PrimaryKey": [1, 2],
                  "Indexes": [{ "Id": 1, "Name": "ByQuantity", "Fields": [3] }]
                }
              ]
            }
            """);

    public static byte[] Saved(LatticeSchema schema)
    {
        using var stream = new MemoryStream();
        schema.Save(stream);
        return stream.ToArray();
    }

    // A record of the entity type of the schema, by name.
    public static LatticeRecord Item(ILatticeSet items, int warehouse, int product, int quantity) => new(items.EntityType)
    {
        ["Warehouse"] = warehouse,
        ["Product"] = product,
        ["Quantity"] = quantity,
    };
}
