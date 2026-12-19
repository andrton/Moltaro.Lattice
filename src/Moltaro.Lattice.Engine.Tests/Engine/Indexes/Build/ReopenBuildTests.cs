using System.Security.Cryptography;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Opening;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Build;

// A master that reopens from its store keeps no secondary index while it replays its journal, and builds each
// one once before it is Ready, from the roots the journal leaves (docs/design/milestone-1-engine-contract.md,
// "Independent base, journal and recovery"; docs/design/ordered-index.md, "The build after a load"):
// - for no entity, one, a leaf of ByNumber full and one more, and enough for trees of three levels, every
//   index of the reopened master holds the entries of a master in memory that made the same writes and built
//   its indexes by inserts, in the shape of a B+tree, its leaves full but the last, with no record of a run
//   and no reserve taken;
// - the indexes it built take inserts, deletes and changes of keys as indexes built by inserts do, and every
//   block of its arena is owned (OwnershipAudit);
// - a journal that leaves one value of a unique index with two owners is reported damaged: the open fails
//   with Unavailable and releases the store, while the same journal without the second owner opens;
// - a reopened master whose arena holds the roots and not the nodes of their index fails its open with
//   Unavailable, releases the store and holds nothing, while the same roots of a type with no index fit it
//   (TwoRegionArena).
// The store is a ControlledProvider, which the test reopens.
public sealed class ReopenBuildTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(61)]
    [InlineData(62)]
    [InlineData(5_000)]
    public async Task Reopened_master_builds_every_index_from_the_roots_it_replayed_with_the_entries_it_held_in_full_leaves(int count)
    {
        var provider = new ControlledProvider();

        await using (var master = await provider.OpenJournalOnlyAsync(BuildSchema.Schema))
        {
            await BuildSchema.InsertAsync(master, 1, count);
        }

        await using var inserted = await EngineMaster.OpenAsync(BuildSchema.Schema);

        await BuildSchema.InsertAsync(inserted, 1, count);

        await using var reopened = await ReopenAsync(provider);
        Assert.True(count == 0 || provider.JournalEntriesRead > 0);

        BuiltIndexes.ExpectSame(inserted, reopened);
        BuiltIndexes.ExpectBuilt(reopened);

        if (count == 5_000)
        {
            Assert.Equal(3, IndexContents.Of(reopened, "Counted", "ByNumber").Height);
        }
    }

    [Fact]
    public async Task Reopened_master_keeps_the_indexes_it_built_through_inserts_deletes_and_changes_of_keys()
    {
        const int Count = 2_000;
        var provider = new ControlledProvider();

        await using (var master = await provider.OpenJournalOnlyAsync(BuildSchema.Schema))
        {
            await BuildSchema.InsertAsync(master, 1, Count);
        }

        await using var inserted = await EngineMaster.OpenAsync(BuildSchema.Schema);
        await using var reopened = await ReopenAsync(provider);
        Assert.True(provider.JournalEntriesRead > 0);

        await BuildSchema.InsertAsync(inserted, 1, Count);
        await BuildSchema.ChangeAsync(inserted, Count);
        await BuildSchema.ChangeAsync(reopened, Count);

        BuiltIndexes.ExpectSame(inserted, reopened);
        BuiltIndexes.ExpectShape(reopened);
        OwnershipAudit.Expect(reopened);
    }

    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reopen_of_a_journal_that_leaves_a_value_of_a_unique_index_with_two_owners_fails_as_damaged_and_releases_the_store(bool twice)
    {
        // The journal is written under a schema whose ByCode is not unique, and read under a catalog of the same
        // store, its identity and its history, that declares it unique.
        var written = new ControlledProvider();

        await using (var master = await written.OpenJournalOnlyAsync(Badges(unique: false)))
        {
            var badges = master.Set("Badge");

            await badges.InsertAsync(BadgeOf(badges, 1, "same"));
            await badges.InsertAsync(BadgeOf(badges, 2, "other"));
            await badges.InsertAsync(BadgeOf(badges, 3, twice ? "same" : "third"));
        }

        var provider = new ControlledProvider { Saved = WithSchema(written.Catalog.ToArray(), Badges(unique: true)), Head = written.Head };

        provider.Journal.AddRange(written.Journal);

        await using var reopened = LatticeDatabase.Create(provider.Options());

        if (!twice)
        {
            await reopened.OpenAsync().AsTask().WaitAsync(Bound);

            Assert.Equal([1L, 2L, 3L], reopened.Set("Badge").Index("ByCode").Find(IndexKey.All).Select(badge => badge.Get<long>("Id")).Order());

            return;
        }

        var failure = await Assert.ThrowsAsync<LatticeException>(() => reopened.OpenAsync().AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Contains("valid committed prefix", failure.Message, StringComparison.Ordinal);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, reopened.State);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
    }

    [Theory]
    [InlineData("Uncounted", true)]
    [InlineData("Counted", false)]
    public async Task Reopened_master_whose_arena_holds_its_roots_and_not_the_nodes_of_their_index_fails_its_open_releases_the_store_and_holds_nothing(string entityType, bool opens)
    {
        var provider = new ControlledProvider();

        await using (var master = await LatticeDatabase.OpenAsync(provider.Options(BuildSchema.Schema)))
        {
            await TwoRegionArena.InsertAsync(master, entityType);
        }

        var allocator = new CountingNativeAllocator();
        await using var reopened = EngineDatabase.Create(provider.Options(), new EngineTestInputs { Arena = TwoRegionArena.Options, Allocator = allocator });

        if (opens)
        {
            await reopened.OpenAsync().AsTask().WaitAsync(Bound);
            Assert.Equal(TwoRegionArena.Count, reopened.Set(entityType).Enumerate().Count());
            await reopened.CloseAsync();
            allocator.ExpectEverythingReturned();

            return;
        }

        var failure = await Assert.ThrowsAsync<LatticeException>(() => reopened.OpenAsync().AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, reopened.State);
        Assert.True(provider.Released);
        allocator.ExpectEverythingReturned();
    }

    private static async Task<EngineDatabase> ReopenAsync(ControlledProvider provider)
    {
        var database = EngineDatabase.Create(provider.Options(), new EngineTestInputs());

        await database.OpenAsync().AsTask().WaitAsync(Bound);

        return database;
    }

    // A schema of one entity type, Badge: the key Id and Code, a String, in the index ByCode, unique or not.
    private static LatticeSchema Badges(bool unique) => LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Badge",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Code", "Type": "String" } ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByCode", "Fields": [2], "Unique": {{(unique ? "true" : "false")}} } ]
            }
          ]
        }
        """);

    private static LatticeRecord BadgeOf(ILatticeSet badges, long id, string code) =>
        new(badges.EntityType) { ["Id"] = id, ["Code"] = code };

    // The catalog given with the schema given in place of its own, sealed again by its digest.
    private static byte[] WithSchema(byte[] catalog, LatticeSchema schema)
    {
        using var saved = new MemoryStream();

        schema.Save(saved);

        byte[] body = [.. catalog[..DurableCatalogTests.SchemaOffset], .. saved.ToArray()];

        return [.. body, .. SHA256.HashData(body)];
    }
}
