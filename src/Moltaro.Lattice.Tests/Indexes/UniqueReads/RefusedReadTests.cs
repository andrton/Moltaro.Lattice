using Moltaro.Lattice.Tests.Indexes.Unique;

namespace Moltaro.Lattice.Tests.Indexes.UniqueReads;

// What the reads by the key of a unique index refuse before anything is read, through a class and by name
// (ILatticeIndex.Get): a viewer that is null, a key the index cannot serve, and a key that more than one entity could
// match. Accounts of UniqueSchemas: ByLogin and ByTenantAndEmail are unique, ByTenant is not.
public sealed class RefusedReadTests
{
    [Theory]
    [InlineData("the default of IndexKey", "ByLogin")]
    [InlineData("a value of another type", "ByLogin")]
    [InlineData("a null for a field that is never null", "ByLogin")]
    [InlineData("more values than fields", "ByLogin")]
    public async Task Key_the_index_cannot_serve_is_refused_by_every_read(string what, string index)
    {
        var key = what switch
        {
            "the default of IndexKey" => default,
            "a value of another type" => IndexKey.Equal(1),
            "a null for a field that is never null" => IndexKey.Equal<string?>(null),
            _ => IndexKey.Equal("ada", "ada"),
        };

        await ExpectRefusedAsync(index, key, what);
    }

    [Theory]
    [InlineData("an index that is not unique", "ByTenant", "not unique")]
    [InlineData("a field without a value", "ByTenantAndEmail", "'Email'")]
    [InlineData("no value at all", "ByLogin", "'Login'")]
    [InlineData("a value that is null", "ByTenantAndEmail", "'Email'")]
    [InlineData("a range", "ByTenantAndEmail", "range")]
    [InlineData("the beginning of a text", "ByTenantAndEmail", "beginning")]
    [InlineData("the beginning of its only field", "ByLogin", "beginning")]
    public async Task Key_that_more_than_one_entity_could_match_is_refused_by_every_read(string what, string index, string reason)
    {
        var key = what switch
        {
            "a value that is null" => IndexKey.Equal("acme", (string?)null),
            "no value at all" => IndexKey.All,
            "a range" => IndexKey.Equal("acme").Range(IndexBound.Inclusive("a"), IndexBound.Inclusive("a")),
            "the beginning of a text" => IndexKey.Equal("acme").ThenStartsWith("ada@acme"),
            "the beginning of its only field" => IndexKey.StartsWith("ada"),
            _ => IndexKey.Equal("acme"),
        };

        await ExpectRefusedAsync(index, key, what);

        // The message says which index and why.
        await using var database = await TestDatabases.OpenMasterAsync(UniqueSchemas.Accounts);
        var refusal = Assert.Throws<ArgumentException>(() => database.Set<Account>().Index(index).Get(key));

        Assert.Contains($"'{index}'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(reason, refusal.Message, StringComparison.Ordinal);
    }

    // Refused for the set itself, also when it has one value or none, or values equal to each other.
    [Theory]
    [InlineData("a set of two values", "ByLogin")]
    [InlineData("a set of one value", "ByLogin")]
    [InlineData("a set of equal values", "ByLogin")]
    [InlineData("an empty set", "ByLogin")]
    [InlineData("a set on the first field", "ByTenantAndEmail")]
    [InlineData("a set on the last field", "ByTenantAndEmail")]
    public async Task Key_with_a_set_of_values_is_refused_by_every_read(string what, string index)
    {
        var key = what switch
        {
            "a set of two values" => IndexKey.In(["ada", "grace"]),
            "a set of one value" => IndexKey.In(["ada"]),
            "a set of equal values" => IndexKey.In(["ada", "ada"]),
            "an empty set" => IndexKey.In<string>([]),
            "a set on the first field" => IndexKey.In(["acme", "globex"]).ThenEqual("ada@acme"),
            _ => IndexKey.Equal("acme").ThenIn(["ada@acme"]),
        };

        await ExpectRefusedAsync(index, key, what);
    }

    [Fact]
    public async Task Null_viewer_is_ArgumentNullException_also_with_a_key_that_is_refused()
    {
        await using var database = await TestDatabases.OpenMasterAsync(UniqueSchemas.Accounts);
        var byClass = database.Set<Account>().Index("ByLogin");
        var byName = database.Set("Account").Index("ByLogin");

        foreach (var key in new[] { IndexKey.Equal("ada"), default })
        {
            Assert.Throws<ArgumentNullException>(() => byClass.TryView<AccountView, int>(key, null!, out _));
            Assert.Throws<ArgumentNullException>(() => byClass.TryView<AccountView, int, int>(key, 1, null!, out _));
            Assert.Throws<ArgumentNullException>(() => byName.TryView<LatticeRecordView, int>(key, null!, out _));
            Assert.Throws<ArgumentNullException>(() => byName.TryView<LatticeRecordView, int, int>(key, 1, null!, out _));
        }
    }

    private static async Task ExpectRefusedAsync(string index, IndexKey key, string what)
    {
        await using var database = await TestDatabases.OpenMasterAsync(UniqueSchemas.Accounts);
        var byClass = database.Set<Account>().Index(index);
        var byName = database.Set("Account").Index(index);

        ExpectRefused(byClass, key, $"{what} through the class");
        ArgumentRefusal.Expect(() => byClass.TryView(key, static (AccountView view) => view.Id, out _), $"{what} through the class by TryView");
        ArgumentRefusal.Expect(() => byClass.TryView(key, 1, static (AccountView view, int state) => state, out _), $"{what} through the class by TryView with state");

        ExpectRefused(byName, key, $"{what} by name");
        ArgumentRefusal.Expect(() => byName.TryView(key, static (LatticeRecordView view) => 1, out _), $"{what} by name by TryView");
        ArgumentRefusal.Expect(() => byName.TryView(key, 1, static (LatticeRecordView view, int state) => state, out _), $"{what} by name by TryView with state");
    }

    private static void ExpectRefused<TEntity>(ILatticeIndex<TEntity> index, IndexKey key, string what)
        where TEntity : class
    {
        ArgumentRefusal.Expect(() => index.Get(key), $"{what} by Get");
        ArgumentRefusal.Expect(() => index.TryGet(key, out _), $"{what} by TryGet");
        ArgumentRefusal.Expect(() => index.TryGet(key, out _, out _), $"{what} by TryGet with the revision");
    }
}
