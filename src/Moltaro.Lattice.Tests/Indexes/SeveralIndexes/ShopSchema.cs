namespace Moltaro.Lattice.Tests.Indexes.SeveralIndexes;

// The orders and the invoices of a shop:
// - Order, bound to the class Order: Id, Region, Created and Total, and Status, which may have no value; the indexes
//   ByRegionAndCreated (Region, Created), ByStatus and ByTotal;
// - Invoice, by name: Id and Status, indexed by ByStatus.
// Orders are 60 whose Created and Total differ in every order, so ByRegionAndCreated and ByTotal have no ties, and
// whose regions and statuses meet in every combination.
internal static class ShopSchema
{
    private const int Count = 60;

    public static LatticeSchema Schema { get; } = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Order", "ClrType": "{{typeof(Order).FullName}}",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Region", "Type": "String" },
                { "Id": 3, "Name": "Created", "Type": "Int64" },
                { "Id": 4, "Name": "Status", "Type": "String", "Nullable": true },
                { "Id": 5, "Name": "Total", "Type": "Decimal" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByRegionAndCreated", "Fields": [2, 3] },
                { "Id": 2, "Name": "ByStatus", "Fields": [4] },
                { "Id": 3, "Name": "ByTotal", "Fields": [5] }
              ]
            },
            {
              "Id": 2, "Name": "Invoice",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Status", "Type": "String", "Nullable": true } ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByStatus", "Fields": [2] } ]
            }
          ]
        }
        """);

    public static IReadOnlyList<Order> Orders { get; } =
    [
        .. Enumerable.Range(1, Count).Select(id => new Order
        {
            Id = id,
            Region = new[] { "EU", "US", "ASIA" }[id % 3],
            Status = new[] { "new", "paid", "sent", null }[id % 4],

            // 61 is prime, so the products differ in every order.
            Created = id * 37 % 61,
            Total = id * 17 % 61,
        }),
    ];

    public static async Task<ILatticeDatabase> OpenAsync()
    {
        var database = await TestDatabases.OpenMasterAsync(Schema);
        await InsertAsync(database);

        return database;
    }

    public static async Task InsertAsync(ILatticeDatabase database)
    {
        foreach (var order in Orders)
        {
            await database.Set<Order>().InsertAsync(order);
        }
    }
}
