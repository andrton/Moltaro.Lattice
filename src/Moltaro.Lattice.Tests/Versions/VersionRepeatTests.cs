using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Tests.Versions;

// The version that a replace or a delete given the object checks is one of the inputs of the write,
// so a repeat with another version is a changed input, refused with OperationConflict. The version
// that an insert or an upsert ignores is not an input. A repeat that finds the original committed
// leaves the version that write produced in the object it is given.
public sealed class VersionRepeatTests
{
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Repeat_of_a_replace_or_a_delete_given_another_version_is_refused_as_a_changed_input()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        await ledgers.InsertAsync(new Ledger { Id = 2, Name = "bank" });
        var first = ledgers.Get(1L)!;
        var firstVersion = first.Version;
        first.Name = "replaced";
        var replaced = await ledgers.ReplaceAsync(first);
        var second = ledgers.Get(2L)!;
        var deleted = await ledgers.DeleteAsync(second);

        // The object of the replace now holds the version the replace produced, not the one it checked.
        var changedReplace = new Ledger { Id = 1, Name = "replaced", Version = first.Version };
        var changedDelete = new Ledger { Id = 2, Name = "bank", Version = second.Version + 1 };

        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => ledgers.ReplaceAsync(changedReplace, replaced.OperationId));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => ledgers.DeleteAsync(changedDelete, deleted.OperationId));

        var sameReplace = new Ledger { Id = 1, Name = "replaced", Version = firstVersion };
        Assert.Equal(replaced.Position, (await ledgers.ReplaceAsync(sameReplace, replaced.OperationId)).Position);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Repeat_of_an_insert_or_an_upsert_given_another_version_returns_the_original_result()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set<Profile>();
        var inserted = await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada", ConcurrencyStamp = "one" });
        var upserted = await profiles.UpsertAsync(new Profile { Id = "grace", Name = "Grace" });

        var insertAgain = await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada", ConcurrencyStamp = "two" }, inserted.OperationId);
        var upsertAgain = await profiles.UpsertAsync(new Profile { Id = "grace", Name = "Grace", ConcurrencyStamp = "given" }, upserted.OperationId);

        Assert.Equal(inserted.Position, insertAgain.Position);
        Assert.Equal(upserted.Position, upsertAgain.Position);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Repeat_that_finds_the_original_committed_leaves_the_version_that_write_produced_in_the_object()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var records = database.Set("Profile");
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        var read = ledgers.Get(1L)!;

        // The reply of the replace is lost: the application repeats it with an object of the same
        // inputs, which holds the version the replace checked.
        var original = new Ledger { Id = 1, Name = "replaced", Version = read.Version };
        var repeated = new Ledger { Id = 1, Name = "replaced", Version = read.Version };
        var replaced = await ledgers.ReplaceAsync(original);

        // A later write gives the entity another version before the repeat arrives.
        var later = ledgers.CreateUpdate(1L);
        later.Assign("Name", "later");
        await later.CommitAsync();

        await ledgers.ReplaceAsync(repeated, replaced.OperationId);

        var insertedRecord = VersionSchema.ProfileRecord(records, "ada", "Ada");
        var repeatedRecord = VersionSchema.ProfileRecord(records, "ada", "Ada");
        var inserted = await records.InsertAsync(insertedRecord);
        await records.InsertAsync(repeatedRecord, inserted.OperationId);

        Assert.Equal(original.Version, repeated.Version);
        Assert.NotEqual(ledgers.Get(1L)!.Version, repeated.Version);
        Assert.Equal(insertedRecord["ConcurrencyStamp"], repeatedRecord["ConcurrencyStamp"]);
    }
}
