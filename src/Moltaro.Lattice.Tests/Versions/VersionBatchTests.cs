using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Tests.Versions;

// In a batch each replace and delete given the object checks its version, and a stale member refuses
// the whole batch, which writes nothing. Once CommitAsync succeeds, each insert, replace and upsert
// member holds the version a read returns; before it, and after a refusal, every object holds what it
// held. A delete by key in a batch stays unconditional.
public sealed class VersionBatchTests
{
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Batch_leaves_the_new_version_in_each_insert_replace_and_upsert_member_once_its_commit_succeeds()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var profiles = database.Set("Profile");
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        var replaced = ledgers.Get(1L)!;
        var replacedVersion = replaced.Version;
        replaced.Name = "replaced";
        var inserted = new Ledger { Id = 2, Name = "inserted" };
        var upserted = VersionSchema.ProfileRecord(profiles, "ada", "Ada");

        using var batch = database.CreateWriteBatch();
        batch.Replace(replaced);
        batch.Insert(inserted);
        batch.Upsert(upserted);

        Assert.Equal(replacedVersion, replaced.Version);
        Assert.Equal(0, inserted.Version);
        Assert.Null(upserted["ConcurrencyStamp"]);

        await batch.CommitAsync();

        Assert.Equal(ledgers.Get(1L)!.Version, replaced.Version);
        Assert.Equal(ledgers.Get(2L)!.Version, inserted.Version);
        Assert.Equal(profiles.Get("ada")!["ConcurrencyStamp"], upserted["ConcurrencyStamp"]);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Stale_member_refuses_its_whole_batch_and_leaves_every_object_as_it_was()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var profiles = database.Set<Profile>();
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        var stale = profiles.Get("ada")!;
        await profiles.ReplaceAsync(profiles.Get("ada")!);
        var current = ledgers.Get(1L)!;
        var currentVersion = current.Version;
        var staleStamp = stale.ConcurrencyStamp;
        current.Name = "replaced";
        stale.Name = "stale";
        var inserted = new Ledger { Id = 2, Name = "inserted" };

        using var batch = database.CreateWriteBatch();
        batch.Replace(current);
        batch.Insert(inserted);
        batch.Replace(stale);

        var refused = await Assert.ThrowsAsync<LatticeException>(async () => await batch.CommitAsync());

        Assert.Equal(LatticeErrorEnum.RevisionConflict, refused.Error);
        Assert.Equal(2, refused.OperationIndex);
        Assert.Equal("cash", ledgers.Get(1L)!.Name);
        Assert.Null(ledgers.Get(2L));
        Assert.Equal(currentVersion, current.Version);
        Assert.Equal(0, inserted.Version);
        Assert.Equal(staleStamp, stale.ConcurrencyStamp);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Batch_delete_by_object_checks_the_version_and_batch_delete_by_key_does_not()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var profiles = database.Set("Profile");
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        await profiles.InsertAsync(VersionSchema.ProfileRecord(profiles, "ada", "Ada"));
        var staleLedger = ledgers.Get(1L)!;
        var staleProfile = profiles.Get("ada")!;
        await ledgers.ReplaceAsync(ledgers.Get(1L)!);
        await profiles.ReplaceAsync(profiles.Get("ada")!);

        using (var byObject = database.CreateWriteBatch())
        {
            byObject.Delete(staleLedger);
            await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => byObject.CommitAsync());
        }

        using (var byRecord = database.CreateWriteBatch())
        {
            byRecord.Delete(staleProfile);
            await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => byRecord.CommitAsync());
        }

        Assert.NotNull(ledgers.Get(1L));
        Assert.NotNull(profiles.Get("ada"));

        using var byKey = database.CreateWriteBatch();
        byKey.Delete<Ledger, long>(1L);
        byKey.Delete("Profile", "ada");
        await byKey.CommitAsync();

        Assert.Null(ledgers.Get(1L));
        Assert.Null(profiles.Get("ada"));
    }
}
