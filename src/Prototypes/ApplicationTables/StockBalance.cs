using Moltaro.Lattice.Schema;

namespace ApplicationTables;

// A row of stock.balance, and the copy of it that every node holds.
internal sealed class StockBalance
{
    public static readonly LatticeSchema Schema = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "StockBalance", "ClrType": "{{typeof(StockBalance).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "String" },
                { "Id": 2, "Name": "Product", "Type": "String" },
                { "Id": 3, "Name": "Quantity", "Type": "Int64" },
                { "Id": 4, "Name": "RowVersion", "Type": "Int64" }
              ],
              "PrimaryKey": [1],
              "Indexes": [{ "Id": 1, "Name": "ByProduct", "Fields": [2] }]
            }
          ]
        }
        """);

    public string Id { get; set; } = "";
    public string Product { get; set; } = "";
    public long Quantity { get; set; }
    public long RowVersion { get; set; }
}
