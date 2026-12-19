using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Tests.Versions;

// The database owns the version. An insert or an upsert ignores the value it is given. After a
// successful insert, replace or upsert, typed or by name, the object that was passed holds the new
// version, the one a read then returns. After a failure it holds what it held, and a delete does not
// touch it. A type without a version gets no write-back (VersionReplaceTests).
public sealed class VersionWriteBackTests
{
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Insert_replace_and_upsert_through_a_class_leave_the_version_a_read_returns_in_the_object()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var profiles = database.Set<Profile>();
        var ledger = new Ledger { Id = 1, Name = "cash" };
        var profile = new Profile { Id = "ada", Name = "Ada" };

        await ledgers.InsertAsync(ledger);
        await profiles.InsertAsync(profile);

        Assert.Equal(ledgers.Get(1L)!.Version, ledger.Version);
        Assert.Equal(profiles.Get("ada")!.ConcurrencyStamp, profile.ConcurrencyStamp);

        ledger.Name = "replaced";
        profile.Name = "replaced";
        await ledgers.ReplaceAsync(ledger);
        await profiles.ReplaceAsync(profile);

        Assert.Equal(ledgers.Get(1L)!.Version, ledger.Version);
        Assert.Equal(profiles.Get("ada")!.ConcurrencyStamp, profile.ConcurrencyStamp);

        ledger.Name = "upserted";
        profile.Name = "upserted";
        await ledgers.UpsertAsync(ledger);
        await profiles.UpsertAsync(profile);

        Assert.Equal(ledgers.Get(1L)!.Version, ledger.Version);
        Assert.Equal(profiles.Get("ada")!.ConcurrencyStamp, profile.ConcurrencyStamp);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Insert_replace_and_upsert_by_name_leave_the_version_a_read_returns_in_the_record()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set("Ledger");
        var profiles = database.Set("Profile");
        var ledger = VersionSchema.LedgerRecord(ledgers, 1, "cash");
        var profile = VersionSchema.ProfileRecord(profiles, "ada", "Ada");

        await ledgers.InsertAsync(ledger);
        await profiles.InsertAsync(profile);

        Assert.Equal(ledgers.Get(1L)!["Version"], ledger["Version"]);
        Assert.Equal(profiles.Get("ada")!["ConcurrencyStamp"], profile["ConcurrencyStamp"]);

        ledger["Name"] = "replaced";
        profile["Name"] = "replaced";
        await ledgers.ReplaceAsync(ledger);
        await profiles.ReplaceAsync(profile);

        Assert.Equal(ledgers.Get(1L)!["Version"], ledger["Version"]);
        Assert.Equal(profiles.Get("ada")!["ConcurrencyStamp"], profile["ConcurrencyStamp"]);

        ledger["Name"] = "upserted";
        profile["Name"] = "upserted";
        await ledgers.UpsertAsync(ledger);
        await profiles.UpsertAsync(profile);

        Assert.Equal(ledgers.Get(1L)!["Version"], ledger["Version"]);
        Assert.Equal(profiles.Get("ada")!["ConcurrencyStamp"], profile["ConcurrencyStamp"]);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Insert_and_upsert_ignore_the_version_they_are_given()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var profiles = database.Set<Profile>();
        var ledger = new Ledger { Id = 1, Name = "cash", Version = 12_345 };
        var profile = new Profile { Id = "ada", Name = "Ada", ConcurrencyStamp = "given by the application" };
        var upserted = new Profile { Id = "grace", Name = "Grace", ConcurrencyStamp = "given by the application" };

        await ledgers.InsertAsync(ledger);
        await profiles.InsertAsync(profile);
        await profiles.UpsertAsync(upserted);

        Assert.NotEqual(12_345, ledgers.Get(1L)!.Version);
        Assert.True(profiles.TryGet("ada", out _, out var revision));
        Assert.Equal(revision.ToString(), profiles.Get("ada")!.ConcurrencyStamp);
        Assert.True(LatticeRevision.TryParse(profiles.Get("grace")!.ConcurrencyStamp, out _));
        Assert.Equal(profiles.Get("grace")!.ConcurrencyStamp, upserted.ConcurrencyStamp);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Failed_insert_replace_upsert_and_delete_leave_the_object_or_the_record_as_it_was()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var records = database.Set("Ledger");
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        var stale = ledgers.Get(1L)!;
        var staleRecord = records.Get(1L)!;
        await ledgers.ReplaceAsync(ledgers.Get(1L)!);
        var duplicate = new Ledger { Id = 1, Name = "duplicate", Version = 77 };
        var invalid = ledgers.Get(1L)!;
        var invalidVersion = invalid.Version;
        invalid.Name = null!;
        var invalidUpsert = new Ledger { Id = 2, Name = null!, Version = 78 };
        var staleVersion = stale.Version;
        var staleRecordVersion = staleRecord["Version"];

        await TestData.ExpectErrorAsync(LatticeErrorEnum.DuplicateKey, () => ledgers.InsertAsync(duplicate));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.ReplaceAsync(stale));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => records.ReplaceAsync(staleRecord));
        await TestData.ExpectValidationFailedAsync("Name", () => ledgers.ReplaceAsync(invalid));
        await TestData.ExpectValidationFailedAsync("Name", () => ledgers.UpsertAsync(invalidUpsert));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.DeleteAsync(stale));

        Assert.Equal(77, duplicate.Version);
        Assert.Equal(staleVersion, stale.Version);
        Assert.Equal(staleRecordVersion, staleRecord["Version"]);
        Assert.Equal(invalidVersion, invalid.Version);
        Assert.Equal(78, invalidUpsert.Version);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Delete_does_not_touch_the_object_it_deletes()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set<Profile>();
        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        await profiles.InsertAsync(new Profile { Id = "grace", Name = "Grace" });
        var profile = profiles.Get("ada")!;
        var batched = profiles.Get("grace")!;
        var stamp = profile.ConcurrencyStamp;
        var batchedStamp = batched.ConcurrencyStamp;

        await profiles.DeleteAsync(profile);
        using (var batch = database.CreateWriteBatch())
        {
            batch.Delete(batched);
            await batch.CommitAsync();
        }

        Assert.Null(profiles.Get("ada"));
        Assert.Equal(stamp, profile.ConcurrencyStamp);
        Assert.Equal("Ada", profile.Name);
        Assert.Null(profiles.Get("grace"));
        Assert.Equal(batchedStamp, batched.ConcurrencyStamp);
        Assert.Equal("Grace", batched.Name);
    }
}
