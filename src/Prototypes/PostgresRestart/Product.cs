namespace PostgresRestart;

// Each version changes both the indexed SKU and the price. Record equality checks all fields.
internal sealed record Product
{
    public long Id { get; init; }
    public string Sku { get; init; } = "";
    public string Name { get; init; } = "";
    public long PriceCents { get; init; }
    public bool Available { get; init; }

    internal static Product Create(long id, bool revised = false) => new()
    {
        Id = id,
        Sku = revised ? $"B-{id:D8}" : $"A-{id:D8}",
        Name = $"Café blend {id}",
        PriceCents = 500 + id * 17 + (revised ? 25 : 0),
        Available = id % 3 != 0,
    };

    internal const string Schema = """
        {
          "SchemaVersion": 1,
          "EntityTypes": [
            {
              "Id": 1,
              "Name": "Product",
              "ClrType": "PostgresRestart.Product",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Sku", "Type": "String" },
                { "Id": 3, "Name": "Name", "Type": "String" },
                { "Id": 4, "Name": "PriceCents", "Type": "Int64" },
                { "Id": 5, "Name": "Available", "Type": "Boolean" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "BySku", "Fields": [2], "Unique": true }
              ]
            }
          ]
        }
        """;
}
