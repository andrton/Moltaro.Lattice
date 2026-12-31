using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Indexes;

// Filtering by several conditions in the database: it copies only the orders that match them all, so the application
// neither receives nor filters the rest. The steps: orders with any of a few statuses; region, statuses and day in one
// index over the three; one user by login; and a page of a region's latest orders, with the statuses as a condition.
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

    // The orders with any of the statuses ticked, in the order of the index, whatever the order of the values. With
    // nothing ticked the set is empty and finds nothing; if that means "any status", search with IndexKey.All.
    private static void FindByStatuses(ILatticeDatabase database)
    {
        var byStatus = database.Set("Order").Index("ByStatus");
        string[] ticked = ["paid", "new"];

        Console.WriteLine($"New or paid: {Describe(byStatus.Find(IndexKey.In(ticked)))}");
    }

    // One index over several fields can answer all the conditions at once: one field may have a set of values, and a
    // value or a range can follow it. The orders come in the order of the index: all new ones before all paid ones,
    // and by date only within one status. For the latest first across statuses, see ShowPage.
    private static void FindInOneIndex(ILatticeDatabase database)
    {
        var byRegionStatusAndCreated = database.Set("Order").Index("ByRegionStatusAndCreated");
        var openInEurope = IndexKey.Equal("EU").ThenIn(["new", "paid"]);
        var onOneDay = openInEurope.ThenEqual(new DateOnly(2026, 3, 2));
        var sinceThatDay = openInEurope.Range(IndexBound.Inclusive(new DateOnly(2026, 3, 2)), null);

        Console.WriteLine($"EU, new or paid, of 2 March: {Describe(byRegionStatusAndCreated.Find(onOneDay))}");
        Console.WriteLine($"EU, new or paid, since 2 March: {Describe(byRegionStatusAndCreated.Find(sinceThatDay))}");
    }

    // A unique index gives a login to one user, so the user is read by it as by a primary key: Get returns an owned
    // copy, and TryView looks at a field in place, without a copy. Both find the user also while a batch moves the
    // login to another one, when Find may not. Find is for everything that can match several entities.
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

    // The latest orders of a region that are new or paid. ByRegionAndCreated has the orders of a region by date, so
    // Find is called on it, and the statuses are a condition of ByStatus; ByRegionStatusAndCreated would give the
    // orders status by status. The search looks at the orders of the region one after another and copies only those
    // that match, and Limit counts only those.
    private static void ShowPage(ILatticeDatabase database)
    {
        var orders = database.Set("Order");
        var newOrPaid = orders.Index("ByStatus").Condition(IndexKey.In(["new", "paid"]));

        var page = orders.Index("ByRegionAndCreated").Find(
            IndexKey.Equal("EU"),
            new LatticeFindOptions { Reverse = true, Limit = 2 },
            newOrPaid);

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
