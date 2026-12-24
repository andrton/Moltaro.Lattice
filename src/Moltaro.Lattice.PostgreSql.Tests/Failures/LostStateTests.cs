using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Positions;
using Moltaro.Lattice.TestSupport.Versions;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A write on a state that a failover of PostgreSQL lost (docs/decisions/session-consistency.md): the next master made
// another state of the same entity by the commit of the same number.
public sealed class LostStateTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [Theory(Skip = NotBuiltYet.Revision)]
    [InlineData("Int64", "replace")]
    [InlineData("String", "delete")]
    [InlineData("Revision", "update")]
    public async Task A_write_that_expects_the_state_of_a_lost_commit_conflicts_on_the_next_master(string token, string kind)
    {
        var store = $"lost_state_{kind}";
        var write = new ExpectingWrite(token, kind, inABatch: false);
        LatticeWriteResult lost;
        KeptState expected;
        await using (var earlier = await OpenAsync(store))
        {
            await write.InsertAsync(earlier, 1, "kept");
            lost = await write.InsertAsync(earlier, 2, "lost");
            expected = write.Read(earlier, 2);
            await database.LoseLastCommitAsync(store);

            // The master faults, so that its close saves no base that holds the lost entity.
            var faulted = await Assert.ThrowsAsync<LatticeException>(() => write.InsertAsync(earlier, 3, "refused"));
            Assert.Equal(LatticeErrorEnum.Unavailable, faulted.Error);
        }

        await using var master = await OpenAsync(store);
        var written = await write.InsertAsync(master, 2, "written");
        Assert.Equal(PositionSequence.Of(lost.Position), PositionSequence.Of(written.Position));

        var refused = await Assert.ThrowsAsync<LatticeException>(() => write.WriteAsync(master, expected, "changed"));

        Assert.Equal(LatticeErrorEnum.RevisionConflict, refused.Error);
        Assert.Equal("written", master.Set(write.EntityType).Get(2L)!["Name"]);
    }

    private async Task<ILatticeDatabase> OpenAsync(string store) => await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceProvider = database.Provider(store),
        Schema = VersionedTypes.Schema,
        LeadershipCheckInterval = TimeSpan.FromDays(1),
        CheckpointAge = TimeSpan.FromDays(1),
    });
}
