using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Tests.Versions;

// Every read fills the version field with the revision of the state it read, in a class, a
// LatticeRecord and a view alike. The String form is the text of LatticeRevision.ToString, which
// Parse reads back. The Int64 form holds 64 of the 128 bits: two states of one entity in one
// history always differ, and 0 is never assigned.
public sealed class VersionReadTests
{
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Every_read_fills_the_Int64_version_with_the_same_value_for_the_same_state()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var records = database.Set("Ledger");
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "cash" });

        var version = ledgers.Get(1L)!.Version;

        Assert.NotEqual(0, version);
        Assert.True(ledgers.TryGet(1L, out var withRevision, out _));
        Assert.Equal(version, withRevision.Version);
        Assert.Equal(version, Assert.Single(ledgers.Enumerate()).Version);
        Assert.Equal(version, Assert.Single(ledgers.Index("ByName").Find(IndexKey.Equal("cash"))).Version);
        Assert.Equal(version, Assert.Single(ledgers.Index("ByName").Find(IndexKey.Equal("cash"), new LatticeFindOptions()).Items).Version);
        Assert.Equal(version, records.Get(1L)!["Version"]);
        Assert.Equal(version, Assert.Single(records.Enumerate())["Version"]);
        Assert.Equal(version, Assert.Single(records.Index("ByName").Find(IndexKey.Equal("cash")))["Version"]);
        Assert.True(records.TryView(1L, static view => view["Version"].Get<long>(), out var viewed));
        Assert.Equal(version, viewed);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task String_version_is_the_text_of_the_revision_TryGet_reports_and_Parse_reads_it_back()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set<Profile>();
        var records = database.Set("Profile");
        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada" });

        Assert.True(profiles.TryGet("ada", out var profile, out var revision));

        Assert.Equal(revision.ToString(), profile.ConcurrencyStamp);
        Assert.Equal(revision, LatticeRevision.Parse(profile.ConcurrencyStamp!));
        Assert.Equal(revision.ToString(), records.Get("ada")!["ConcurrencyStamp"]);
        Assert.Equal(revision.ToString(), Assert.Single(profiles.Enumerate()).ConcurrencyStamp);
        Assert.Equal(revision.ToString(), Assert.Single(profiles.Index("ByName").Find(IndexKey.Equal("Ada"))).ConcurrencyStamp);
        Assert.True(records.TryView("ada", static view => (view["ConcurrencyStamp"].GetString(), view.Revision), out var viewed));
        Assert.Equal(revision.ToString(), viewed.Item1);
        Assert.Equal(revision, viewed.Revision);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task A_read_after_a_change_has_a_new_version_and_a_read_before_it_keeps_its_own()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var profiles = database.Set<Profile>();
        await profiles.InsertAsync(new Profile { Id = "ada", Name = "Ada" });
        var before = profiles.Get("ada")!;

        var rename = profiles.CreateUpdate("ada");
        rename.Assign("Name", "Ada Lovelace");
        await rename.CommitAsync();
        var after = profiles.Get("ada")!;

        Assert.NotEqual(before.ConcurrencyStamp, after.ConcurrencyStamp);
        Assert.True(profiles.TryGet("ada", out _, out var revision));
        Assert.Equal(revision.ToString(), after.ConcurrencyStamp);
        Assert.Equal("Ada", before.Name);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Int64_version_is_never_0_and_differs_between_every_two_states_of_one_entity()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var ledger = new Ledger { Id = 1, Name = "state 0" };
        await ledgers.InsertAsync(ledger);
        var versions = new List<long> { ledgers.Get(1L)!.Version };

        for (var state = 1; state <= 100; state++)
        {
            ledger.Name = $"state {state}";
            await ledgers.ReplaceAsync(ledger);
            versions.Add(ledgers.Get(1L)!.Version);
        }

        // A delete and a new insert under the same key is another state of that key.
        await ledgers.DeleteAsync(1L);
        await ledgers.InsertAsync(new Ledger { Id = 1, Name = "again" });
        versions.Add(ledgers.Get(1L)!.Version);

        Assert.DoesNotContain(0L, versions);
        Assert.Equal(versions.Count, versions.Distinct().Count());
    }
}
