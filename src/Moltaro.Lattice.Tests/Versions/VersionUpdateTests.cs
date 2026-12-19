using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Tests.Versions;

// A partial update keeps its explicit expected revision; it may not assign the version, which the
// database owns. The revision of a String version is LatticeRevision.Parse of its text; an Int64
// version does not convert, so its update takes the revision from TryGet. Every update gives the
// entity a new version.
public sealed class VersionUpdateTests
{
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Partial_update_that_assigns_the_version_is_an_ArgumentException_at_the_assignment()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        await database.Set<Ledger>().InsertAsync(new Ledger { Id = 1, Name = "cash" });
        await database.Set<Profile>().InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        var ledger = database.Set<Ledger>().CreateUpdate(1L);
        var profile = database.Set("Profile").CreateUpdate("ada");

        Assert.Throws<ArgumentException>(() => ledger.Assign("Version", 5L));
        Assert.Throws<ArgumentException>(() => ledger.Assign<long?>("Version", null));
        Assert.Throws<ArgumentException>(() => profile.Assign("ConcurrencyStamp", "text"));
        Assert.Throws<ArgumentException>(() => profile.Assign<string?>("ConcurrencyStamp", null));
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Partial_update_on_the_revision_of_a_String_version_succeeds_once_and_then_conflicts()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set<Profile>();
        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        var expected = LatticeRevision.Parse(profiles.Get("ada")!.ConcurrencyStamp!);

        var first = profiles.CreateUpdate("ada");
        first.Assign("Name", "Ada Lovelace");
        await first.CommitAsync(expected);

        var second = profiles.CreateUpdate("ada");
        second.Assign("Name", "Ada King");
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => second.CommitAsync(expected));

        var after = profiles.Get("ada")!;
        Assert.Equal("Ada Lovelace", after.Name);
        Assert.NotEqual(expected, LatticeRevision.Parse(after.ConcurrencyStamp!));
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Partial_update_gives_an_Int64_versioned_entity_a_new_version()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });
        Assert.True(ledgers.TryGet(1L, out var before, out var revision));

        var rename = ledgers.CreateUpdate(1L);
        rename.Assign("Name", "bank");
        await rename.CommitAsync(revision);

        Assert.NotEqual(before.Version, ledgers.Get(1L)!.Version);
    }
}
