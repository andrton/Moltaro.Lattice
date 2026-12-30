namespace Moltaro.Lattice.Tests.Indexes.SeveralIndexes;

// A search over several indexes returns the orders that match its key and every condition, each once, in the order of the
// index it is called on, by name and through a class (ILatticeIndex.Find). The expected answers are made from the
// orders of ShopSchema.
public sealed class SeveralIndexesTests
{
    [Theory(Skip = SkipReason.NewSearches)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_over_two_and_three_indexes_finds_what_matches_every_condition_in_the_order_of_the_called_index(bool reverse)
    {
        await using var database = await ShopSchema.OpenAsync();
        var options = new LatticeFindOptions { Reverse = reverse };

        foreach (var called in CalledWith())
        {
            foreach (var first in Conditions())
            {
                Expect(database, called, [first], options);

                foreach (var second in Conditions())
                {
                    Expect(database, called, [first, second], options);
                }
            }
        }
    }

    [Theory(Skip = SkipReason.NewSearches)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Offset_Limit_and_HasMore_count_only_what_matches_everything(bool reverse)
    {
        await using var database = await ShopSchema.OpenAsync();
        var called = new Clause("ByRegionAndCreated", IndexKey.In(["EU", "US"]), order => order.Region is "EU" or "US");

        // At both ends of the matches of the key stand orders that this condition rejects, so a search that counts
        // them says that more follow where nothing does.
        var status = new Clause("ByStatus", IndexKey.In<string?>(["sent", null]), order => order.Status is "sent" or null);
        var count = ShopSchema.Orders.Count(order => called.Matches(order) && status.Matches(order));

        foreach (var (offset, limit) in new (int, int?)[] { (0, 1), (3, 4), (0, count), (0, count - 1), (count - 1, 1), (count - 1, 2), (4, null), (count, 1), (count + 5, null) })
        {
            Expect(database, called, [status], new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = limit });
        }
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Kept_condition_serves_several_searches_and_sees_the_writes_between_them()
    {
        await using var database = await ShopSchema.OpenAsync();
        var orders = database.Set<Order>();
        var sent = orders.Index("ByStatus").Condition(IndexKey.Equal("sent"));
        long[] SentOf(string region) => [.. orders.Index("ByRegionAndCreated").Find(IndexKey.Equal(region), sent).Select(order => order.Id).Order()];
        long[] expected = [.. ShopSchema.Orders.Where(order => order is { Region: "EU", Status: "sent" }).Select(order => order.Id)];

        Assert.Equal(expected, SentOf("EU"));

        await orders.InsertAsync(new Order { Id = 1000, Region = "EU", Created = 1000, Status = "sent", Total = 1000 });

        Assert.Equal([.. expected, 1000L], SentOf("EU"));
        Assert.Equal(
            ShopSchema.Orders.Where(order => order.Status == "sent" && order.Total < 30).OrderBy(order => order.Total).Select(order => order.Id),
            orders.Index("ByTotal").Find(IndexKey.All.Range(null, IndexBound.Exclusive(30m)), sent).Select(order => order.Id));
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Condition_of_another_entity_type_or_of_another_database_is_ArgumentException()
    {
        await using var database = await ShopSchema.OpenAsync();
        await using var other = await ShopSchema.OpenAsync();
        var key = IndexKey.Equal("new");
        var byClass = database.Set<Order>().Index("ByStatus");
        var byName = database.Set("Order").Index("ByStatus");
        var ofInvoices = database.Set("Invoice").Index("ByStatus").Condition(key);
        var ofOther = other.Set("Order").Index("ByStatus").Condition(key);
        var ofOtherByClass = other.Set<Order>().Index("ByStatus").Condition(key);

        ArgumentRefusal.Expect(() => byName.Find(key, ofInvoices), "a condition of another entity type by Find");
        ArgumentRefusal.Expect(() => byName.Find(key, new LatticeFindOptions(), ofInvoices), "a condition of another entity type by Find with options");
        ArgumentRefusal.Expect(() => byName.Find(key, byName.Condition(key), ofOther), "a condition of another database after a good one, by name");
        ArgumentRefusal.Expect(() => byClass.Find(key, new LatticeFindOptions(), ofOtherByClass), "a condition of another database through the class");
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Child_at_the_position_of_the_last_write_finds_what_matches_every_condition()
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync(ShopSchema.Schema);
        await using var child = await TestDatabases.OpenChildAsync(master);

        await ShopSchema.InsertAsync(master);
        await child.WaitForPositionAsync(master.Position, TestWait.Bound);

        foreach (var condition in Conditions())
        {
            Expect(child, CalledWith()[0], [condition], new LatticeFindOptions { Reverse = true });
        }
    }

    // The keys of the index a search is called on: exact leading fields, a set, a range and the whole index.
    private static Clause[] CalledWith() =>
    [
        new("ByRegionAndCreated", IndexKey.Equal("EU"), order => order.Region == "EU"),
        new("ByRegionAndCreated", IndexKey.In(["US", "EU"]).Range(IndexBound.Inclusive(20L), null), order => order.Region is "US" or "EU" && order.Created >= 20),
        new("ByRegionAndCreated", IndexKey.In(["US", "EU"]).Range(null, IndexBound.Exclusive(40L)), order => order.Region is "US" or "EU" && order.Created < 40),
        new("ByRegionAndCreated", IndexKey.In(["US", "EU"]).Range(IndexBound.Exclusive(10L), IndexBound.Inclusive(45L)), order => order.Region is "US" or "EU" && order.Created is > 10 and <= 45),
        new("ByTotal", IndexKey.All.Range(IndexBound.Exclusive(5m), IndexBound.Inclusive(50m)), order => order.Total is > 5 and <= 50),
        new("ByTotal", IndexKey.All, _ => true),
    ];

    // Exact, null, set and range conditions; one that no order matches, one that every order matches; and one of the
    // index the search is called on. Taken in pairs they name one index twice.
    private static Clause[] Conditions() =>
    [
        new("ByStatus", IndexKey.Equal("new"), order => order.Status == "new"),
        new("ByStatus", IndexKey.Equal<string?>(null), order => order.Status is null),
        new("ByStatus", IndexKey.In<string?>(["paid", null, "new"]), order => order.Status is "paid" or "new" or null),
        new("ByStatus", IndexKey.Equal("none"), _ => false),
        new("ByStatus", IndexKey.In<string>([]), _ => false),
        new("ByStatus", IndexKey.All, _ => true),
        new("ByTotal", IndexKey.All.Range(IndexBound.Inclusive(10m), IndexBound.Exclusive(40m)), order => order.Total is >= 10 and < 40),
        new("ByRegionAndCreated", IndexKey.Equal("EU").Range(null, IndexBound.Inclusive(30L)), order => order.Region == "EU" && order.Created <= 30),
    ];

    private static void Expect(ILatticeDatabase database, Clause called, Clause[] others, LatticeFindOptions options)
    {
        // Neither called index has ties, so an answer is one sequence.
        Clause[] all = [called, .. others];
        var matches = ShopSchema.Orders.Where(order => all.All(clause => clause.Matches(order)));
        var ordered = called.Index == "ByTotal"
            ? matches.OrderBy(order => order.Total)
            : matches.OrderBy(order => order.Region, StringComparer.Ordinal).ThenBy(order => order.Created);
        List<long> ids = [.. ordered.Select(order => order.Id)];

        if (options.Reverse)
        {
            ids.Reverse();
        }

        Expect(database.Set<Order>().Index, order => order.Id, called, others, options, ids);
        Expect(database.Set("Order").Index, record => record.Get<long>("Id"), called, others, options, ids);
    }

    private static void Expect<TEntity>(Func<string, ILatticeIndex<TEntity>> index, Func<TEntity, long> idOf, Clause called, Clause[] others,
        LatticeFindOptions options, List<long> ids)
        where TEntity : class
    {
        LatticeIndexCondition<TEntity>[] conditions = [.. others.Select(clause => index(clause.Index).Condition(clause.Key))];
        var found = index(called.Index).Find(called.Key, options, conditions);

        Assert.Equal(ids.Skip(options.Offset).Take(options.Limit ?? ids.Count), found.Items.Select(idOf));
        Assert.Equal(options.Limit is { } limit && options.Offset + limit < ids.Count, found.HasMore);

        if (options is { Reverse: false, Offset: 0, Limit: null })
        {
            Assert.Equal(ids, index(called.Index).Find(called.Key, conditions).Select(idOf));
        }
    }
}
