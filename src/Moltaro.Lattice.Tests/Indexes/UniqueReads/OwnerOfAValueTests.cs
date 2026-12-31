using Moltaro.Lattice.Tests.Indexes.Unique;

namespace Moltaro.Lattice.Tests.Indexes.UniqueReads;

// What an application does with a read by the full key of a unique index beside the read itself (ReadByUniqueKeyTests): it
// updates what it read, its viewer fails, and it makes keys of a composite reference and of a value that is gone.
public sealed class OwnerOfAValueTests
{
    // Parcel is by name. Its depot is a reference to an entity whose key has two values, and one field of ByDepotAndShelf.
    private static readonly LatticeSchema Parcels = LatticeSchema.Compile("""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Parcel",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Depot", "Type": "Reference", "EntityType": "Depot" },
                { "Id": 3, "Name": "Shelf", "Type": "Int32" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByDepotAndShelf", "Fields": [2, 3], "Unique": true } ]
            },
            {
              "Id": 2, "Name": "Depot",
              "Fields": [ { "Id": 1, "Name": "City", "Type": "String" }, { "Id": 2, "Name": "Number", "Type": "Int32" } ],
              "PrimaryKey": [1, 2]
            }
          ]
        }
        """);

    [Fact]
    public async Task Revision_of_the_owner_is_the_condition_of_a_partial_update_and_refuses_one_after_another_write()
    {
        await using var database = await OpenAsync();
        var accounts = database.Set<Account>();
        var byLogin = accounts.Index("ByLogin");

        Assert.True(byLogin.TryGet(IndexKey.Equal("ada"), out var ada, out var revision));
        var first = accounts.CreateUpdate(ada.Id);
        first.Assign("Tenant", "globex");
        await first.CommitAsync(revision);

        Assert.Equal("globex", byLogin.Get(IndexKey.Equal("ada"))!.Tenant);

        var second = accounts.CreateUpdate(ada.Id);
        second.Assign("Tenant", "initech");
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => second.CommitAsync(revision));

        Assert.True(database.Set("Account").Index("ByLogin").TryView(IndexKey.Equal("ada"), static (LatticeRecordView view) => view.Revision, out revision));
        var third = accounts.CreateUpdate(ada.Id);
        third.Assign("Tenant", "initech");
        await third.CommitAsync(revision);

        Assert.Equal("initech", byLogin.Get(IndexKey.Equal("ada"))!.Tenant);
    }

    // A close waits for the reads that are inside, so it would not end after a viewer that kept its read there.
    [Fact]
    public async Task Exception_of_a_viewer_reaches_the_caller_as_it_is_and_the_read_is_over()
    {
        await using var database = await OpenAsync();
        var byClass = database.Set<Account>().Index("ByLogin");
        var byName = database.Set("Account").Index("ByLogin");
        var failure = new InvalidOperationException("The viewer failed.");

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(
            () => byClass.TryView(IndexKey.Equal("ada"), failure, static (AccountView view, Exception thrown) => Fail(thrown), out _)));
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(
            () => byName.TryView(IndexKey.Equal("ada"), failure, static (LatticeRecordView view, Exception thrown) => Fail(thrown), out _)));

        Assert.Equal(1, byClass.Get(IndexKey.Equal("ada"))!.Id);
        await database.CloseAsync().AsTask().WaitAsync(TestWait.Bound);
    }

    // An entry of an index holds a copy of a short text and shares a long one with the entity.
    [Theory]
    [InlineData("ada")]
    [InlineData("a login that is longer than the bytes of a text of which an entry holds a copy")]
    public async Task Key_made_of_the_value_of_an_entity_just_deleted_finds_nobody_until_another_takes_it(string login)
    {
        await using var database = await TestDatabases.OpenMasterAsync(UniqueSchemas.Accounts);
        var accounts = database.Set<Account>();
        var byLogin = accounts.Index("ByLogin");
        await accounts.InsertAsync(new Account { Id = 1, Login = login, Tenant = "acme" });
        var key = IndexKey.Equal(accounts.Get(1L)!.Login);

        await accounts.DeleteAsync(1L);
        Assert.Null(byLogin.Get(key));

        await accounts.InsertAsync(new Account { Id = 2, Login = login, Tenant = "acme" });
        Assert.Equal(2, byLogin.Get(key)!.Id);
    }

    [Fact]
    public async Task Composite_reference_is_one_value_of_the_key_and_every_part_of_it_counts()
    {
        await using var database = await TestDatabases.OpenMasterAsync(Parcels);
        var parcels = database.Set("Parcel");
        var byDepotAndShelf = parcels.Index("ByDepotAndShelf");
        await InsertAsync(1, PrimaryKey.Create("Kyiv", 1), shelf: 1);
        await InsertAsync(2, PrimaryKey.Create("Kyiv", 2), shelf: 1);
        await InsertAsync(3, PrimaryKey.Create("Lviv", 1), shelf: 1);
        await InsertAsync(4, PrimaryKey.Create("Kyiv", 1), shelf: 2);

        Assert.Equal(1L, OwnerOf(PrimaryKey.Create("Kyiv", 1), shelf: 1));
        Assert.Equal(2L, OwnerOf(PrimaryKey.Create("Kyiv", 2), shelf: 1));
        Assert.Equal(3L, OwnerOf(PrimaryKey.Create("Lviv", 1), shelf: 1));
        Assert.Equal(4L, OwnerOf(PrimaryKey.Create("Kyiv", 1), shelf: 2));
        Assert.Null(OwnerOf(PrimaryKey.Create("Kyiv", 2), shelf: 2));

        ValueTask<LatticeWriteResult> InsertAsync(long id, PrimaryKey depot, int shelf) =>
            parcels.InsertAsync(UniqueSchemas.RecordOf(parcels, id, ("Depot", depot), ("Shelf", shelf)));

        long? OwnerOf(PrimaryKey depot, int shelf)
        {
            var key = IndexKey.Equal(depot, shelf);
            var viewed = byDepotAndShelf.TryView(key, static (LatticeRecordView view) => view["Id"].Get<long>(), out var id);

            Assert.Equal(byDepotAndShelf.Get(key)?["Id"], viewed ? id : null);

            return viewed ? id : null;
        }
    }

    private static async Task<ILatticeDatabase> OpenAsync()
    {
        var database = await TestDatabases.OpenMasterAsync(UniqueSchemas.Accounts);
        await database.Set<Account>().InsertAsync(new Account { Id = 1, Login = "ada", Tenant = "acme" });

        return database;
    }

    private static int Fail(Exception failure) => throw failure;
}
