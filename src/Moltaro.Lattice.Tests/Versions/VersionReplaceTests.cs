using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Tests.Versions;

// A replace of a versioned entity compares the version of the object with the current revision on
// the master, in the same ordered write. A stale version, a missing entity, an unset version (0, null
// or empty) and any value the database did not assign fail with RevisionConflict and change nothing.
// So two replaces from the same version end with exactly one success. An entity type without a
// version replaces unconditionally.
public sealed class VersionReplaceTests
{
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Two_replaces_from_the_same_Int64_version_through_a_class_end_with_exactly_one_success()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        var first = ledgers.Get(1L)!;
        var second = ledgers.Get(1L)!;
        first.Name = "first";
        second.Name = "second";

        await VersionSchema.ExpectExactlyOneSuccessAsync(ledgers.ReplaceAsync(first), ledgers.ReplaceAsync(second));

        Assert.Contains(ledgers.Get(1L)!.Name, new[] { "first", "second" });
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Two_replaces_from_the_same_Int64_version_by_name_end_with_exactly_one_success()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set("Ledger");
        await ledgers.InsertAsync(VersionSchema.LedgerRecord(ledgers, 1, "cash"));
        var first = ledgers.Get(1L)!;
        var second = ledgers.Get(1L)!;
        first["Name"] = "first";
        second["Name"] = "second";

        await VersionSchema.ExpectExactlyOneSuccessAsync(ledgers.ReplaceAsync(first), ledgers.ReplaceAsync(second));
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Two_replaces_from_the_same_String_version_through_a_class_end_with_exactly_one_success()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set<Profile>();
        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        var first = profiles.Get("ada")!;
        var second = profiles.Get("ada")!;
        first.Name = "first";
        second.Name = "second";

        await VersionSchema.ExpectExactlyOneSuccessAsync(profiles.ReplaceAsync(first), profiles.ReplaceAsync(second));
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Two_replaces_from_the_same_String_version_by_name_end_with_exactly_one_success()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set("Profile");
        await profiles.InsertAsync(VersionSchema.ProfileRecord(profiles, "ada", "Ada"));
        var first = profiles.Get("ada")!;
        var second = profiles.Get("ada")!;
        first["Name"] = "first";
        second["Name"] = "second";

        await VersionSchema.ExpectExactlyOneSuccessAsync(profiles.ReplaceAsync(first), profiles.ReplaceAsync(second));
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Replace_with_the_version_read_before_a_success_conflicts_and_changes_nothing()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        var stale = ledgers.Get(1L)!;
        var edited = ledgers.Get(1L)!;
        edited.Name = "edited";
        await ledgers.ReplaceAsync(edited);

        stale.Name = "stale";
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.ReplaceAsync(stale));

        Assert.Equal("edited", ledgers.Get(1L)!.Name);

        // The object of the success holds the new version, so its second edit is not stale.
        edited.Name = "edited again";
        await ledgers.ReplaceAsync(edited);
        Assert.Equal("edited again", ledgers.Get(1L)!.Name);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Replace_of_an_entity_that_is_missing_or_was_deleted_and_inserted_again_conflicts()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set<Profile>();
        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        var held = profiles.Get("ada")!;

        await profiles.DeleteAsync("ada");
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => profiles.ReplaceAsync(held));

        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada again" });
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => profiles.ReplaceAsync(held));

        Assert.Equal("Ada again", profiles.Get("ada")!.Name);
    }

    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData(null)]
    [InlineData("")]
    public async Task Replace_with_an_unset_String_version_conflicts_through_a_class_and_by_name_even_when_the_entity_exists(string? stamp)
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set<Profile>();
        var records = database.Set("Profile");
        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        var record = VersionSchema.ProfileRecord(records, "ada", "unset");
        record["ConcurrencyStamp"] = stamp;

        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => profiles.ReplaceAsync(new Profile { Id = "ada", Name = "unset", ConcurrencyStamp = stamp }));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => records.ReplaceAsync(record));

        Assert.Equal("Ada", profiles.Get("ada")!.Name);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Replace_with_an_unset_Int64_version_conflicts_even_when_the_entity_exists()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var records = database.Set("Ledger");
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });

        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.ReplaceAsync(new Ledger { Id = 1, Name = "unset", Version = 0 }));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => records.ReplaceAsync(VersionSchema.LedgerRecord(records, 1, "unset")));

        Assert.Equal("cash", ledgers.Get(1L)!.Name);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Replace_with_a_version_the_database_did_not_assign_to_that_entity_conflicts()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        await using var other = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set<Profile>();
        var ledgers = database.Set<Ledger>();
        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        await profiles.InsertAsync(new Profile { Id = "grace", Name = "Grace" });
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        await ledgers.InsertAsync(new Ledger { Id = 2, Name = "bank" });
        await other.Set<Profile>().InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        await other.Set<Ledger>().InsertAsync(new Ledger { Id = 1, Name = "cash" });

        var stamp = await VersionSchema.StampWithALetterAsync(profiles, "ada");
        var upperCase = stamp.ToUpperInvariant();
        Assert.NotEqual(stamp, upperCase);

        string?[] foreignStamps =
        [
            upperCase,
            profiles.Get("grace")!.ConcurrencyStamp,
            other.Set<Profile>().Get("ada")!.ConcurrencyStamp,
            default(LatticeRevision).ToString(),
            "0123456789abcdef0123456789abcdef",
            "not a revision",
        ];
        long[] foreignVersions =
        [
            ledgers.Get(2L)!.Version,
            other.Set<Ledger>().Get(1L)!.Version,
            ledgers.Get(1L)!.Version + 1,
        ];

        foreach (var foreignStamp in foreignStamps)
        {
            await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => profiles.ReplaceAsync(new Profile { Id = "ada", Name = "foreign", ConcurrencyStamp = foreignStamp }));
        }

        foreach (var version in foreignVersions)
        {
            await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.ReplaceAsync(new Ledger { Id = 1, Name = "foreign", Version = version }));
        }

        Assert.Equal("Ada", profiles.Get("ada")!.Name);
        Assert.Equal("cash", ledgers.Get(1L)!.Name);
    }

    [Fact]
    public async Task Entity_type_without_a_version_replaces_unconditionally_and_leaves_the_object_as_it_was()
    {
        await using var database = await TestDatabases.OpenMasterAsync();
        var users = database.Set<User>();
        await users.InsertAsync(new User { Id = 1, Name = "Ada" });
        var first = users.Get(1L)!;
        var second = users.Get(1L)!;
        first.Name = "first";
        second.Name = "second";

        await users.ReplaceAsync(first);
        await users.ReplaceAsync(second);

        Assert.Equal("second", users.Get(1L)!.Name);
        Assert.Equal("first", first.Name);
        Assert.Equal(1, first.Id);
    }
}
