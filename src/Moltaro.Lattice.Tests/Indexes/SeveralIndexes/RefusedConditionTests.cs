namespace Moltaro.Lattice.Tests.Indexes.SeveralIndexes;

// What a search with conditions refuses at the call, through a class and by name (ILatticeIndex.Condition and Find),
// and a search with an empty list of conditions, which is the ordinary one. Which argument is named shows which check
// came first: the options, the key, then the conditions.
public sealed class RefusedConditionTests
{
    public static IEnumerable<TheoryDataRow<string>> WrongKeys =>
        [new("the default of IndexKey"), new("a value of another type"), new("more values than fields"), new("a range with no field left")];

    [Theory]
    [MemberData(nameof(WrongKeys))]
    public async Task Key_the_index_cannot_serve_is_refused_by_Condition_and_by_Find_before_a_null_condition(string what)
    {
        await using var database = await TestDatabases.OpenMasterAsync(ShopSchema.Schema);
        var key = what switch
        {
            "the default of IndexKey" => default,
            "a value of another type" => IndexKey.Equal(1),
            "more values than fields" => IndexKey.Equal("new", "paid"),
            _ => IndexKey.Equal("new").Range(IndexBound.Inclusive("a"), null),
        };

        ExpectKeyRefused(database.Set<Order>().Index("ByStatus"), key, $"{what} through the class");
        ExpectKeyRefused(database.Set("Order").Index("ByStatus"), key, $"{what} by name");
    }

    [Fact]
    public async Task Null_condition_is_ArgumentException_at_the_call()
    {
        await using var database = await TestDatabases.OpenMasterAsync(ShopSchema.Schema);

        ExpectNullRefused(database.Set<Order>().Index("ByStatus"));
        ExpectNullRefused(database.Set("Order").Index("ByStatus"));
    }

    [Fact]
    public async Task Null_options_are_ArgumentNullException_before_anything_else()
    {
        await using var database = await TestDatabases.OpenMasterAsync(ShopSchema.Schema);

        ExpectNullOptionsRefused(database.Set<Order>().Index("ByStatus"));
        ExpectNullOptionsRefused(database.Set("Order").Index("ByStatus"));
    }

    [Fact]
    public async Task Find_with_an_empty_list_of_conditions_answers_as_the_ordinary_Find()
    {
        await using var database = await ShopSchema.OpenAsync();
        var byClass = database.Set<Order>().Index("ByRegionAndCreated");
        var byName = database.Set("Order").Index("ByRegionAndCreated");
        var key = IndexKey.Equal("EU");
        var options = new LatticeFindOptions { Reverse = true, Offset = 1, Limit = 3 };

        List<long> forward = [.. ShopSchema.Orders.Where(order => order.Region == "EU").OrderBy(order => order.Created).Select(order => order.Id)];
        List<long> page = [.. Enumerable.Reverse(forward).Skip(1).Take(3)];

        Assert.Equal(forward, byClass.Find(key, []).Select(order => order.Id));
        Assert.Equal(forward, byName.Find(key, []).Select(record => record.Get<long>("Id")));
        Assert.Equal(page, byClass.Find(key, options, []).Items.Select(order => order.Id));
        Assert.Equal(page, byName.Find(key, options, []).Items.Select(record => record.Get<long>("Id")));
        Assert.True(byClass.Find(key, options, []).HasMore);
    }

    private static void ExpectKeyRefused<TEntity>(ILatticeIndex<TEntity> index, IndexKey key, string what)
        where TEntity : class
    {
        LatticeIndexCondition<TEntity> none = null!;

        ArgumentRefusal.Expect(() => index.Condition(key), $"{what} by Condition");
        ArgumentRefusal.Expect(() => index.Find(key, none), $"{what} by Find");
        ArgumentRefusal.Expect(() => index.Find(key, new LatticeFindOptions(), none), $"{what} by Find with options");

        Assert.Equal("key", Assert.Throws<ArgumentException>(() => index.Find(key, none)).ParamName);
        Assert.Equal("key", Assert.Throws<ArgumentException>(() => index.Find(key, new LatticeFindOptions(), none)).ParamName);
    }

    private static void ExpectNullOptionsRefused<TEntity>(ILatticeIndex<TEntity> index)
        where TEntity : class
    {
        LatticeIndexCondition<TEntity> none = null!;

        Assert.Throws<ArgumentNullException>(() => index.Find(IndexKey.Equal("new"), null!, []));
        Assert.Throws<ArgumentNullException>(() => index.Find(default, null!, none));
    }

    // At the call, and not at the first step of the lazy search.
    private static void ExpectNullRefused<TEntity>(ILatticeIndex<TEntity> index)
        where TEntity : class
    {
        LatticeIndexCondition<TEntity> none = null!;
        var key = IndexKey.Equal("new");

        ArgumentRefusal.Expect(() => index.Find(key, none), "a null condition by Find");
        ArgumentRefusal.Expect(() => index.Find(key, new LatticeFindOptions(), none), "a null condition by Find with options");
        Assert.Equal("conditions", Assert.Throws<ArgumentException>(() => index.Find(key, none)).ParamName);
    }
}
