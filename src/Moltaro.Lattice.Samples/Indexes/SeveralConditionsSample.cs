using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Indexes;

// Filtering by several conditions at once. A person who looks for orders ticks a region and a few statuses, and
// wants the latest orders first, a page at a time. The database checks every condition before it copies an order.
//   Order.ByStatus                  (Status)
//   Order.ByRegionAndCreated        (Region, Created)
//   Order.ByRegionStatusAndCreated  (Region, Status, Created)
//   User.ByLogin                    (Login)    unique
internal static class SeveralConditionsSample
{
    private const string SchemaJson = """
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Order",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Region", "Type": "String" },
                { "Id": 3, "Name": "Status", "Type": "String" },
                { "Id": 4, "Name": "Created", "Type": "DateOnly" }
              ],
              "PrimaryKey": [1],
              "Indexes": [
                { "Id": 1, "Name": "ByStatus", "Fields": [3] },
                { "Id": 2, "Name": "ByRegionAndCreated", "Fields": [2, 4] },
                { "Id": 3, "Name": "ByRegionStatusAndCreated", "Fields": [2, 3, 4] }
              ]
            },
            {
              "Id": 2, "Name": "User",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Login", "Type": "String" },
                { "Id": 3, "Name": "Name", "Type": "String" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByLogin", "Fields": [2], "Unique": true } ]
            }
          ]
        }
        """;

    public static async Task RunAsync()
    {
        Console.WriteLine("== Several conditions ==");

        await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "shop",
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = LatticeSchema.Compile(SchemaJson),
        });

        await FillAsync(database);

        FindByStatuses(database);
        FindInOneIndex(database);
        ReadUserByLogin(database);
        ShowPage(database);
        Console.WriteLine();
    }

    // The orders with any of the statuses ticked. They come in the order of the index, whatever the order of the
    // values, and a list with nothing ticked finds nothing.
    private static void FindByStatuses(ILatticeDatabase database)
    {
        var byStatus = database.Set("Order").Index("ByStatus");
        string[] ticked = ["paid", "new"];

        Console.WriteLine($"New or paid: {Describe(byStatus.Find(IndexKey.In(ticked)))}");
    }

    // On an index over several fields one field may have a set of values, and the fields after it go on: a value of
    // their own, or a range.
    private static void FindInOneIndex(ILatticeDatabase database)
    {
        var index = database.Set("Order").Index("ByRegionStatusAndCreated");
        var openInEurope = IndexKey.Equal("EU").ThenIn(["new", "paid"]);
        var onOneDay = openInEurope.ThenEqual(new DateOnly(2026, 3, 2));
        var sinceThatDay = openInEurope.Range(IndexBound.Inclusive(new DateOnly(2026, 3, 2)), null);

        Console.WriteLine($"EU, new or paid, of 2 March: {Describe(index.Find(onOneDay))}");
        Console.WriteLine($"EU, new or paid, since 2 March: {Describe(index.Find(sinceThatDay))}");
    }

    // A unique index gives a login to one user, so the user is read by it as by a primary key: an owned copy, or a
    // look at one field in place, without a copy.
    private static void ReadUserByLogin(ILatticeDatabase database)
    {
        var byLogin = database.Set("User").Index("ByLogin");
        var user = byLogin.Get(IndexKey.Equal("ada"));

        Console.WriteLine($"Login ada: user {user?["Id"]}");

        if (byLogin.TryView(IndexKey.Equal("ada"), static (LatticeRecordView view) => view["Name"].GetString(), out var name))
        {
            Console.WriteLine($"Name of ada: {name}");
        }

        Console.WriteLine($"Login nobody: {(byLogin.Get(IndexKey.Equal("nobody")) is null ? "absent" : "found")}");
    }

    // A page over two indexes: Find is called on the index whose order the page needs, and the statuses are a
    // condition of another index. Limit counts only the orders that match both.
    private static void ShowPage(ILatticeDatabase database)
    {
        var orders = database.Set("Order");
        var open = orders.Index("ByStatus").Condition(IndexKey.In(["new", "paid"]));

        var page = orders.Index("ByRegionAndCreated").Find(
            IndexKey.Equal("EU"),
            new LatticeFindOptions { Reverse = true, Limit = 2 },
            open);

        Console.WriteLine($"EU, new or paid, the latest two: {Describe(page.Items)}; more follow: {page.HasMore}");
    }

    private static async Task FillAsync(ILatticeDatabase database)
    {
        var orders = database.Set("Order");
        (string Region, string Status, int Day)[] rows =
        [
            ("EU", "new", 1), ("EU", "paid", 2), ("US", "new", 2), ("EU", "sent", 3), ("EU", "new", 4), ("US", "paid", 5), ("EU", "sent", 6),
        ];

        foreach (var (place, row) in rows.Index())
        {
            await orders.InsertAsync(new LatticeRecord(orders.EntityType)
            {
                ["Id"] = place + 1L,
                ["Region"] = row.Region,
                ["Status"] = row.Status,
                ["Created"] = new DateOnly(2026, 3, row.Day),
            });
        }

        var users = database.Set("User");
        await users.InsertAsync(new LatticeRecord(users.EntityType) { ["Id"] = 1L, ["Login"] = "ada", ["Name"] = "Ada Lovelace" });
    }

    private static string Describe(IEnumerable<LatticeRecord> orders) =>
        string.Join(", ", orders.Select(order => $"{order["Id"]} ({order["Region"]}, {order["Status"]}, {order["Created"]:yyyy-MM-dd})"));
}
