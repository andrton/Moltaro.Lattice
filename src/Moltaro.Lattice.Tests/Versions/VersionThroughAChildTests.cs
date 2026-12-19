using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Tests.Versions;

// A child loads the version declaration with the schema and fills the version of what it reads as
// its master does. A replace through a child is compared with the current revision on the master, in
// the same ordered write as one made there, and the object passed to the child holds the new version
// once the write returns. A batch through a child leaves in each member the version of that member, by its
// number in the batch.
public sealed class VersionThroughAChildTests
{
    [Fact]
    public async Task Child_loads_the_version_with_the_schema_and_reads_the_version_its_master_reads()
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync(VersionSchema.Schema);
        await using var child = await TestDatabases.OpenChildAsync(master);
        var written = await master.Set<Profile>().InsertAsync(new Profile { Id = "ada", Name = "Ada" });

        await child.WaitForPositionAsync(written.Position);

        Assert.Equal("ConcurrencyStamp", child.Set("Profile").EntityType.Version?.Name);
        Assert.Equal(master.Set<Profile>().Get("ada")!.ConcurrencyStamp, child.Set<Profile>().Get("ada")!.ConcurrencyStamp);
        Assert.Equal(master.Set("Profile").Get("ada")!["ConcurrencyStamp"], child.Set("Profile").Get("ada")!["ConcurrencyStamp"]);
    }

    [Fact]
    public async Task Replace_through_a_child_conflicts_on_a_stale_version_and_otherwise_leaves_the_new_version_in_the_object()
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync(VersionSchema.Schema);
        await using var child = await TestDatabases.OpenChildAsync(master);
        var written = await master.Set<Ledger>().InsertAsync(new Ledger { Id = 1, Name = "cash" });
        await child.WaitForPositionAsync(written.Position);
        var ledgers = child.Set<Ledger>();
        var stale = ledgers.Get(1L)!;
        var current = ledgers.Get(1L)!;
        current.Name = "through the child";

        await ledgers.ReplaceAsync(current);

        Assert.Equal(ledgers.Get(1L)!.Version, current.Version);
        Assert.Equal(master.Set<Ledger>().Get(1L)!.Version, current.Version);

        stale.Name = "stale";
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.ReplaceAsync(stale));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => ledgers.DeleteAsync(stale));
        Assert.Equal("through the child", master.Set<Ledger>().Get(1L)!.Name);
    }

    [Fact]
    public async Task Batch_through_a_child_leaves_in_each_member_the_version_both_nodes_read_and_a_batch_replaces_from_them()
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync(VersionSchema.Schema);
        await using var child = await TestDatabases.OpenChildAsync(master);
        var ledgers = child.Set<Ledger>();
        Ledger[] members = [new() { Id = 1, Name = "cash" }, new() { Id = 2, Name = "bank" }, new() { Id = 3, Name = "card" }];
        var profile = new Profile { Id = "ada", Name = "Ada" };

        using var insert = child.CreateWriteBatch();
        foreach (var member in members)
        {
            insert.Insert(member);
        }

        insert.Insert(profile);
        var inserted = await insert.CommitAsync();
        await child.WaitForPositionAsync(inserted.Position);

        // The members share the position of their batch, so their numbers in it are what tells their versions apart.
        Assert.Equal(members.Length, members.Select(member => member.Version).Distinct().Count());
        foreach (var member in members)
        {
            Assert.Equal(master.Set<Ledger>().Get(member.Id)!.Version, member.Version);
            Assert.Equal(ledgers.Get(member.Id)!.Version, member.Version);
        }

        Assert.Equal(master.Set<Profile>().Get("ada")!.ConcurrencyStamp, profile.ConcurrencyStamp);

        using var replace = child.CreateWriteBatch();
        foreach (var member in members)
        {
            member.Name += " replaced";
            replace.Replace(member);
        }

        profile.Name = "Ada Lovelace";
        replace.Replace(profile);
        await replace.CommitAsync();

        Assert.Equal("card replaced", master.Set<Ledger>().Get(3L)!.Name);
        Assert.Equal(master.Set<Ledger>().Get(3L)!.Version, members[2].Version);
        Assert.Equal(master.Set<Profile>().Get("ada")!.ConcurrencyStamp, profile.ConcurrencyStamp);
    }

    [Fact]
    public async Task Two_replaces_from_the_same_version_through_a_child_and_on_the_master_end_with_exactly_one_success()
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync(VersionSchema.Schema);
        await using var child = await TestDatabases.OpenChildAsync(master);
        var written = await master.Set("Profile").InsertAsync(VersionSchema.ProfileRecord(master.Set("Profile"), "ada", "Ada"));
        await child.WaitForPositionAsync(written.Position);
        var onTheMaster = master.Set("Profile").Get("ada")!;
        var throughTheChild = child.Set("Profile").Get("ada")!;
        onTheMaster["Name"] = "on the master";
        throughTheChild["Name"] = "through the child";

        await VersionSchema.ExpectExactlyOneSuccessAsync(
            child.Set("Profile").ReplaceAsync(throughTheChild),
            master.Set("Profile").ReplaceAsync(onTheMaster));
    }
}
