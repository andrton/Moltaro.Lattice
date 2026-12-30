using System.Linq.Expressions;

namespace Moltaro.Lattice.Tests.Indexes.Search;

// The ways to write a call of Find all compile and mean what they look like, through a class and by name (ILatticeIndex).
// Options written as new() or as a bare null are the options and not a condition. That a call compiles is half of what
// is stated here. No condition can be made yet, so a null stands for one, and the refusal names what was taken for what.
public sealed class FindCallFormsTests
{
    private static readonly IndexKey Key = IndexKey.Equal(36);

    [Fact]
    public async Task Options_written_as_new_without_a_type_are_the_options()
    {
        await using var database = await OpenAsync();

        Expect(database.Users().Index("ByAgeAndName"), user => user.Id);
        Expect(database.Set("User").Index("ByAgeAndName"), record => record.Get<long>("Id"));

        static void Expect<TEntity>(ILatticeIndex<TEntity> index, Func<TEntity, long> idOf)
            where TEntity : class
        {
            LatticeIndexCondition<TEntity> condition = null!;
            var found = index.Find(Key, new() { Limit = 1 });

            Assert.Equal([1L], found.Items.Select(idOf));
            Assert.True(found.HasMore);
            ExpectConditionRefused(() => index.Find(Key, new() { Limit = 1 }, condition));
        }
    }

    [Fact]
    public async Task Bare_null_after_the_key_is_the_options()
    {
        await using var database = await OpenAsync();

        Expect(database.Users().Index("ByAgeAndName"));
        Expect(database.Set("User").Index("ByAgeAndName"));

        static void Expect<TEntity>(ILatticeIndex<TEntity> index)
            where TEntity : class
        {
            LatticeIndexCondition<TEntity> condition = null!;

            Assert.Throws<ArgumentNullException>("options", () => index.Find(Key, null!));
            Assert.Throws<ArgumentNullException>("options", () => index.Find(Key, null!, condition));
        }
    }

    [Fact]
    public async Task Conditions_are_written_one_after_another_or_as_an_array_or_left_out()
    {
        await using var database = await OpenAsync();

        Expect(database.Users().Index("ByAgeAndName"), user => user.Id);
        Expect(database.Set("User").Index("ByAgeAndName"), record => record.Get<long>("Id"));

        static void Expect<TEntity>(ILatticeIndex<TEntity> index, Func<TEntity, long> idOf)
            where TEntity : class
        {
            LatticeIndexCondition<TEntity> condition = null!;
            LatticeIndexCondition<TEntity>[] conditions = [condition, condition];
            var options = new LatticeFindOptions();

            Assert.Equal([1L, 2L], index.Find(Key).Select(idOf));
            Assert.Equal([1L, 2L], index.Find(Key, options).Items.Select(idOf));

            ExpectConditionRefused(() => index.Find(Key, condition));
            ExpectConditionRefused(() => index.Find(Key, condition, condition));
            ExpectConditionRefused(() => index.Find(Key, conditions));
            ExpectConditionRefused(() => index.Find(Key, options, condition));
            ExpectConditionRefused(() => index.Find(Key, options, condition, condition));
            ExpectConditionRefused(() => index.Find(Key, options, conditions));
        }
    }

    // An expression tree holds no call with a span, so these are the calls without conditions.
    [Fact]
    public async Task Calls_without_conditions_stand_in_an_expression_tree()
    {
        await using var database = await OpenAsync();
        var index = database.Users().Index("ByAgeAndName");
        var options = new LatticeFindOptions();
        Expression<Func<ILatticeIndex<User>, IEnumerable<User>>> lazy = users => users.Find(Key);
        Expression<Func<ILatticeIndex<User>, LatticeFindResult<User>>> together = users => users.Find(Key, options);

        Assert.Equal([1L, 2L], lazy.Compile()(index).Select(user => user.Id));
        Assert.Equal([1L, 2L], together.Compile()(index).Items.Select(user => user.Id));
    }

    private static void ExpectConditionRefused(Func<object> find) =>
        Assert.Equal("conditions", Assert.Throws<ArgumentException>(find).ParamName);

    private static async Task<ILatticeDatabase> OpenAsync()
    {
        var database = await TestDatabases.OpenMasterAsync();

        await database.Users().InsertAsync(new User { Id = 1, Name = "Ada", Age = 36 });
        await database.Users().InsertAsync(new User { Id = 2, Name = "Grace", Age = 36 });

        return database;
    }
}
