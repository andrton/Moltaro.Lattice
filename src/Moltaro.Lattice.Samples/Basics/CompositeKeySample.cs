using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Basics;

internal static class CompositeKeySample
{
    public static async Task RunAsync()
    {
        Console.WriteLine("== Orders by warehouse and number ==");
        var key = PrimaryKey.Create("East", 17);
        var schema = LatticeSchema.Compile($$"""
            {
              "Enums": [
                { "Id": 1, "Name": "State", "Open": true, "Members": [ { "Name": "New", "Value": 1 } ] }
              ],
              "EntityTypes": [
                {
                  "Id": 1, "Name": "Order", "ClrType": "{{typeof(Order).FullName}}",
                  "Fields": [
                    { "Id": 1, "Name": "Number", "Type": "Int64" },
                    { "Id": 2, "Name": "Warehouse", "Type": "String", "Comparison": "OrdinalIgnoreCase" },
                    { "Id": 3, "Name": "State", "Type": "Enum", "Enum": "State" }
                  ],
                  "PrimaryKey": [2, 1]
                },
                {
                  "Id": 2, "Name": "Shipment",
                  "Fields": [
                    { "Id": 1, "Name": "Id", "Type": "Int32" },
                    { "Id": 2, "Name": "Order", "Type": "Reference", "EntityType": "Order" }
                  ],
                  "PrimaryKey": [1]
                }
              ]
            }
            """);

        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "orders",
            Schema = schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        });

        var orders = database.Set<Order>();
        await orders.InsertAsync(new Order { Warehouse = "East", Number = 17, State = 9 });
        var shipments = database.Set("Shipment");
        await shipments.InsertAsync(new LatticeRecord(shipments.EntityType) { ["Id"] = 1, ["Order"] = key });

        var reference = shipments.Get(1)!.Get<PrimaryKey>("Order");
        var order = orders.Get(reference)!;
        var record = database.Set("Order").Get(PrimaryKey.Create("EAST", 17L))!;
        Console.WriteLine($"{order.Warehouse} order {reference.Get<long>(1)} has state {record["State"]}.");
        Console.WriteLine();
    }
}
