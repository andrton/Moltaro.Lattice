using Moltaro.Lattice.Tests.Indexes.SeveralIndexes;

namespace Moltaro.Lattice.Tests.Indexes.Counting;

// What a count refuses at the call, through a class and by name: what Find refuses of a key and of conditions, in the same order.
public sealed class RefusedCountTests
{
    public static TheoryData<string> WrongKeys => ["the default of IndexKey", "a value of another type", "more values than fields", "a range with no field left"];

    [Theory]
    [MemberData(nameof(WrongKeys))]
    public async Task Key_the_index_cannot_serve_is_refused_before_a_null_condition(string what)
    {
        await using var database = await TestDatabases.OpenMasterAsync(ShopSchema.Schema);
        var key = what switch
        {
            "the default of IndexKey" => default,
            "a value of another type" => IndexKey.Equal(1),
            "more values than fields" => IndexKey.Equal("new", "paid"),
            _ => IndexKey.Equal("new").Range(IndexBound.Inclusive("a"), null),
        };

        Expect(database.Set<Order>().Index("ByStatus"), $"{what} through the class");
        Expect(database.Set("Order").Index("ByStatus"), $"{what} by name");

        void Expect<TEntity>(ILatticeIndex<TEntity> index, string form)
            where TEntity : class
        {
            ArgumentRefusal.Expect(() => index.Count(key), form);
            ArgumentRefusal.Expect(() => index.Count(key, null!), $"{form} with a null condition");
            Assert.Equal("key", Assert.Throws<ArgumentException>(() => index.Count(key, null!)).ParamName);
        }
    }

    [Fact]
    public async Task Null_condition_and_one_of_another_entity_type_or_database_are_refused_after_a_good_one()
    {
        await using var database = await TestDatabases.OpenMasterAsync(ShopSchema.Schema);
        await using var other = await TestDatabases.OpenMasterAsync(ShopSchema.Schema);
        var key = IndexKey.Equal("new");
        var byStatus = database.Set("Order").Index("ByStatus");
        var byStatusOfClass = database.Set<Order>().Index("ByStatus");

        ArgumentRefusal.Expect(() => byStatus.Count(key, byStatus.Condition(key), null!), "a null condition by name");
        ArgumentRefusal.Expect(() => byStatusOfClass.Count(key, byStatusOfClass.Condition(key), null!), "a null condition through the class");
        ArgumentRefusal.Expect(() => byStatus.Count(key, byStatus.Condition(key), database.Set("Invoice").Index("ByStatus").Condition(key)), "a condition of another entity type");
        ArgumentRefusal.Expect(() => byStatusOfClass.Count(key, other.Set<Order>().Index("ByStatus").Condition(key)), "a condition of another database");
        Assert.Equal("conditions", Assert.Throws<ArgumentException>(() => byStatus.Count(key, [null!])).ParamName);
    }
}
