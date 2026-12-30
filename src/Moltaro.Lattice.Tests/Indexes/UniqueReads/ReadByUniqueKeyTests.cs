using Moltaro.Lattice.Tests.Indexes.Unique;

namespace Moltaro.Lattice.Tests.Indexes.UniqueReads;

// The five reads by the full key of a unique index answer as the reads by primary key do, through a class and by name
// (ILatticeIndex.Get). Accounts of UniqueSchemas: ByLogin covers one field, ByTenantAndEmail two.
public sealed class ReadByUniqueKeyTests
{
    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Every_read_finds_the_owner_of_a_value_as_the_reads_by_primary_key_do()
    {
        await using var database = await OpenAsync();

        ExpectOwner(database, "ByLogin", IndexKey.Equal("ada"), 1);
        ExpectOwner(database, "ByLogin", IndexKey.Equal("grace"), 2);
        ExpectOwner(database, "ByTenantAndEmail", IndexKey.Equal("acme", "ada@acme"), 1);
        ExpectOwner(database, "ByTenantAndEmail", IndexKey.Equal("globex", "ada@acme"), 3);
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Every_read_of_a_value_that_no_entity_has_says_absent_and_runs_no_viewer()
    {
        await using var database = await OpenAsync();
        await database.Set<Account>().DeleteAsync(3L);

        ExpectAbsent(database, "ByLogin", IndexKey.Equal("nobody"));
        ExpectAbsent(database, "ByLogin", IndexKey.Equal("ADA"));
        ExpectAbsent(database, "ByTenantAndEmail", IndexKey.Equal("acme", "nobody@acme"));
        ExpectAbsent(database, "ByTenantAndEmail", IndexKey.Equal("globex", "ada@acme"));
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Value_that_two_entities_exchange_in_one_batch_is_found_under_its_new_owner_after_it()
    {
        await using var database = await OpenAsync();
        var ada = database.Set<Account>().Get(1L)!;
        var grace = database.Set<Account>().Get(2L)!;
        (ada.Login, grace.Login) = (grace.Login, ada.Login);

        using var swap = database.CreateWriteBatch();
        swap.Replace(ada);
        swap.Replace(grace);
        await swap.CommitAsync();

        ExpectOwner(database, "ByLogin", IndexKey.Equal("ada"), 2);
        ExpectOwner(database, "ByLogin", IndexKey.Equal("grace"), 1);
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Value_moved_by_a_delete_and_an_insert_in_one_batch_is_found_under_its_new_owner_after_it()
    {
        await using var database = await OpenAsync();

        using var move = database.CreateWriteBatch();
        move.Delete<Account, long>(1L);
        move.Insert(new Account { Id = 9, Login = "ada", Tenant = "acme", Email = "ada@acme" });
        await move.CommitAsync();

        ExpectOwner(database, "ByLogin", IndexKey.Equal("ada"), 9);
        ExpectOwner(database, "ByTenantAndEmail", IndexKey.Equal("acme", "ada@acme"), 9);
    }

    [Fact(Skip = SkipReason.NewSearches)]
    public async Task Child_at_the_position_of_the_last_write_finds_the_owner()
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync(UniqueSchemas.Accounts);
        await using var child = await TestDatabases.OpenChildAsync(master);

        await InsertAsync(master);
        await child.WaitForPositionAsync(master.Position, TestWait.Bound);

        ExpectOwner(child, "ByLogin", IndexKey.Equal("ada"), 1);
        ExpectAbsent(child, "ByLogin", IndexKey.Equal("nobody"));
    }

    private static async Task<ILatticeDatabase> OpenAsync()
    {
        var database = await TestDatabases.OpenMasterAsync(UniqueSchemas.Accounts);
        await InsertAsync(database);

        return database;
    }

    private static async Task InsertAsync(ILatticeDatabase database)
    {
        var accounts = database.Set<Account>();

        await accounts.InsertAsync(new Account { Id = 1, Login = "ada", Tenant = "acme", Email = "ada@acme" });
        await accounts.InsertAsync(new Account { Id = 2, Login = "grace", Tenant = "acme" });
        await accounts.InsertAsync(new Account { Id = 3, Login = "alan", Tenant = "globex", Email = "ada@acme" });
    }

    // Every read by the key gives what the read of the same form by the primary key of the owner gives.
    private static void ExpectOwner(ILatticeDatabase database, string index, IndexKey key, long owner)
    {
        var accounts = database.Set<Account>();
        var records = database.Set("Account");
        var byClass = accounts.Index(index);
        var byName = records.Index(index);

        Assert.True(accounts.TryGet(owner, out var expected, out var expectedRevision));

        Assert.Equal(ValuesOf(expected), ValuesOf(byClass.Get(key)));
        Assert.True(byClass.TryGet(key, out var account));
        Assert.Equal(ValuesOf(expected), ValuesOf(account));
        Assert.True(byClass.TryGet(key, out account, out var revision));
        Assert.Equal(ValuesOf(expected), ValuesOf(account));
        Assert.Equal(expectedRevision, revision);
        Assert.True(byClass.TryView(key, static (AccountView view) => (view.Id, view.Login.GetString()), out var viewed));
        Assert.Equal((expected.Id, expected.Login), viewed);
        Assert.True(byClass.TryView(key, 10L, static (AccountView view, long added) => view.Id + added, out var sum));
        Assert.Equal(expected.Id + 10, sum);

        Assert.Equal(ValuesOf(expected), ValuesOf(byName.Get(key)));
        Assert.True(byName.TryGet(key, out var record));
        Assert.Equal(ValuesOf(expected), ValuesOf(record));
        Assert.True(byName.TryGet(key, out record, out revision));
        Assert.Equal(ValuesOf(expected), ValuesOf(record));
        Assert.Equal(expectedRevision, revision);
        Assert.True(byName.TryView(key, static (LatticeRecordView view) => (view["Id"].Get<long>(), view["Login"].GetString(), view.Revision), out var viewedByName));
        Assert.Equal((expected.Id, expected.Login, expectedRevision), viewedByName);
        Assert.True(byName.TryView(key, "Tenant", static (LatticeRecordView view, string field) => view[field].GetString(), out var tenant));
        Assert.Equal(expected.Tenant, tenant);
    }

    private static void ExpectAbsent(ILatticeDatabase database, string index, IndexKey key)
    {
        var byClass = database.Set<Account>().Index(index);
        var byName = database.Set("Account").Index(index);

        Assert.Null(byClass.Get(key));
        Assert.False(byClass.TryGet(key, out var account));
        Assert.Null(account);
        Assert.False(byClass.TryGet(key, out account, out var revision));
        Assert.Null(account);
        Assert.Equal(default, revision);
        Assert.False(byClass.TryView(key, static (AccountView view) => Viewed(), out var viewed));
        Assert.Equal(0, viewed);
        Assert.False(byClass.TryView(key, 1, static (AccountView view, int state) => Viewed(), out _));

        Assert.Null(byName.Get(key));
        Assert.False(byName.TryGet(key, out var record));
        Assert.Null(record);
        Assert.False(byName.TryGet(key, out record, out revision));
        Assert.Null(record);
        Assert.Equal(default, revision);
        Assert.False(byName.TryView(key, static (LatticeRecordView view) => Viewed(), out viewed));
        Assert.Equal(0, viewed);
        Assert.False(byName.TryView(key, 1, static (LatticeRecordView view, int state) => Viewed(), out _));
    }

    private static int Viewed() => throw new InvalidOperationException("The viewer ran although no entity has the value.");

    private static object?[] ValuesOf(Account? account) =>
        account is null ? [] : [account.Id, account.Login, account.Tenant, account.Email];

    private static object?[] ValuesOf(LatticeRecord? record) =>
        record is null ? [] : [record["Id"], record["Login"], record["Tenant"], record["Email"]];
}
