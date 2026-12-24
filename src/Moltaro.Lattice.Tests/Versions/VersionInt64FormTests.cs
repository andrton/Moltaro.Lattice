using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Positions;

namespace Moltaro.Lattice.Tests.Versions;

// The bounds of the Int64 version (the remarks of LatticeEntityType.Version): it keeps the sequence of a
// state in 48 bits and the number of its batch member in 16, so two members of one batch 65,536 apart share a
// value and members fewer apart do not; and no state has the value 0. Ledger n is member n of a batch.
public sealed class VersionInt64FormTests
{
    [Fact]
    public async Task Members_of_one_batch_65_536_apart_share_an_Int64_version_and_members_65_535_apart_do_not()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        using var batch = database.CreateWriteBatch();
        for (var id = 1L; id <= 65_537; id++)
        {
            batch.Insert(new Ledger { Id = id, Name = $"member {id}" });
        }

        await batch.CommitAsync();

        Assert.Equal(ledgers.Get(1L)!.Version, ledgers.Get(65_537L)!.Version);
        Assert.NotEqual(ledgers.Get(1L)!.Version, ledgers.Get(65_536L)!.Version);
        Assert.NotEqual(ledgers.Get(2L)!.Version, ledgers.Get(65_537L)!.Version);
    }

    // Takes the place of the first assertion above.
    [Fact(Skip = NotBuiltYet.Revision)]
    public async Task Members_of_one_batch_65_536_apart_have_different_Int64_versions()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        using var batch = database.CreateWriteBatch();
        for (var id = 1L; id <= 65_537; id++)
        {
            batch.Insert(new Ledger { Id = id, Name = $"member {id}" });
        }

        await batch.CommitAsync();

        Assert.NotEqual(ledgers.Get(1L)!.Version, ledgers.Get(65_537L)!.Version);
    }

    [Fact]
    public async Task Int64_version_of_the_first_write_and_of_the_first_member_of_a_batch_is_not_0()
    {
        await using var database = await VersionSchema.OpenMasterAsync();
        var ledgers = database.Set<Ledger>();
        var opened = database.Position;

        var first = await ledgers.InsertAsync(new Ledger { Id = 1, Name = "first" });
        using var batch = database.CreateWriteBatch();
        batch.Insert(new Ledger { Id = 2, Name = "first member" });
        batch.Insert(new Ledger { Id = 3, Name = "second member" });
        await batch.CommitAsync();

        Assert.Equal(PositionSequence.Of(opened) + 1, PositionSequence.Of(first.Position));
        Assert.NotEqual(0, ledgers.Get(1L)!.Version);
        Assert.NotEqual(0, ledgers.Get(2L)!.Version);
    }
}
