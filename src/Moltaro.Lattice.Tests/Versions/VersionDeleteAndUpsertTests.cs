using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Tests.Versions;

// A delete given the object checks its version as a replace does: a stale, unset or foreign version,
// or a missing entity, fails with RevisionConflict and deletes nothing. A delete by key stays
// unconditional and reports an absent key as an ordinary result. An upsert checks no version. An
// entity type without a version deletes by object unconditionally.
public sealed class VersionDeleteAndUpsertTests
{
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Delete_by_object_with_a_stale_version_fails_and_deletes_nothing_through_a_class_and_by_name()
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

        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.DeleteAsync(staleLedger));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => profiles.DeleteAsync(staleProfile));

        Assert.NotNull(ledgers.Get(1L));
        Assert.NotNull(profiles.Get("ada"));
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Delete_by_object_with_the_current_version_deletes()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var profiles = database.Set("Profile");
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        await profiles.InsertAsync(VersionSchema.ProfileRecord(profiles, "ada", "Ada"));

        var ledger = await ledgers.DeleteAsync(ledgers.Get(1L)!);
        var profile = await profiles.DeleteAsync(profiles.Get("ada")!);

        Assert.True(ledger.Changed);
        Assert.True(profile.Changed);
        Assert.Null(ledgers.Get(1L));
        Assert.Null(profiles.Get("ada"));
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Delete_by_object_with_an_unset_or_foreign_version_or_of_a_missing_entity_fails_and_deletes_nothing()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var profiles = database.Set<Profile>();
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        await ledgers.InsertAsync(new Ledger { Id = 2, Name = "bank" });
        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        var missing = ledgers.Get(2L)!;
        await ledgers.DeleteAsync(2L);
        var stamp = await VersionSchema.StampWithALetterAsync(profiles, "ada");
        var upperCase = stamp.ToUpperInvariant();
        Assert.NotEqual(stamp, upperCase);

        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.DeleteAsync(new Ledger { Id = 1, Version = 0 }));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.DeleteAsync(new Ledger { Id = 1, Version = missing.Version }));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => profiles.DeleteAsync(new Profile { Id = "ada", ConcurrencyStamp = null }));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => profiles.DeleteAsync(new Profile { Id = "ada", ConcurrencyStamp = "" }));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => profiles.DeleteAsync(new Profile { Id = "ada", ConcurrencyStamp = upperCase }));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.DeleteAsync(missing));

        Assert.NotNull(ledgers.Get(1L));
        Assert.NotNull(profiles.Get("ada"));
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Delete_by_key_of_a_versioned_entity_is_unconditional_and_reports_an_absent_key()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var profiles = database.Set("Profile");
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        await profiles.InsertAsync(VersionSchema.ProfileRecord(profiles, "ada", "Ada"));

        Assert.True((await ledgers.DeleteAsync(1L)).Changed);
        Assert.True((await profiles.DeleteAsync("ada")).Changed);
        Assert.False((await ledgers.DeleteAsync(1L)).Changed);
        Assert.False((await profiles.DeleteAsync("ada")).Changed);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Upsert_of_a_versioned_entity_checks_no_version()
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

        staleLedger.Name = "upserted";
        staleProfile["Name"] = "upserted";
        await ledgers.UpsertAsync(staleLedger);
        await profiles.UpsertAsync(staleProfile);
        await ledgers.UpsertAsync(new Ledger { Id = 2, Name = "unset", Version = 0 });

        Assert.Equal("upserted", ledgers.Get(1L)!.Name);
        Assert.Equal("upserted", profiles.Get("ada")!["Name"]);
        Assert.Equal("unset", ledgers.Get(2L)!.Name);
    }

    [Fact]
    public async Task Entity_type_without_a_version_deletes_by_object_unconditionally()
    {
        await using var database = await TestDatabases.OpenMasterAsync();
        var users = database.Set<User>();
        var settings = database.Set("Setting");
        await users.InsertAsync(new User { Id = 1, Name = "Ada" });
        await settings.InsertAsync(new LatticeRecord(settings.EntityType) { ["Name"] = "theme", ["Value"] = "dark", ["Priority"] = 1 });

        var user = await users.DeleteAsync(new User { Id = 1, Name = "another name" });
        var setting = await settings.DeleteAsync(new LatticeRecord(settings.EntityType) { ["Name"] = "theme", ["Value"] = "light", ["Priority"] = 2 });
        var absent = await users.DeleteAsync(new User { Id = 1, Name = "Ada" });

        Assert.True(user.Changed);
        Assert.True(setting.Changed);
        Assert.False(absent.Changed);
        Assert.Null(users.Get(1L));
        Assert.Null(settings.Get("theme"));
    }
}
