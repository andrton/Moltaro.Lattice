using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// Positions after a failover of PostgreSQL to a standby that had not received the last commit
// (docs/decisions/session-consistency.md): the store then holds other data where the lost commit was, and its next master
// does not take a position of that commit for one of the data it holds.
public sealed class LostPositionTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [Fact(Skip = NotBuiltYet.Leadership)]
    public async Task The_next_master_of_a_store_that_lost_a_commit_refuses_its_position_and_takes_the_one_before_it()
    {
        const string store = "lost_position";
        LatticePosition kept;
        LatticePosition lost;
        await using (var earlier = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store)))
        {
            var written = earlier.Set("Item");
            kept = (await written.InsertAsync(Item(written, 1, 1))).Position;
            lost = (await written.InsertAsync(Item(written, 2, 2))).Position;
            await database.LoseLastCommitAsync(store);

            // The master faults, so that its close saves no base that holds the lost entity.
            var refused = await Assert.ThrowsAsync<LatticeException>(() => written.InsertAsync(Item(written, 3, 3)).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        }

        await using var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store));
        await ExpectRefusedAsync(master, lost);

        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 4, 4));

        await ExpectRefusedAsync(master, lost);
        await master.WaitForPositionAsync(kept);
    }

    // The standby received neither the open of the first master nor its write, so the open of the second starts from the
    // same number and the same position. The first has lost its connection and does not know yet that it no longer leads.
    [Fact(Skip = NotBuiltYet.Leadership)]
    public async Task Two_masters_that_open_the_same_stored_state_refuse_the_positions_of_each_other()
    {
        const string store = "same_state";
        await using (var earlier = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store)))
        {
            var written = earlier.Set("Item");
            await written.InsertAsync(Item(written, 1, 1));
        }

        var number = await database.LeadershipNumberAsync(store);
        var first = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store));
        try
        {
            var ofFirst = first.Set("Item");
            var byFirst = await ofFirst.InsertAsync(Item(ofFirst, 2, 2));
            Assert.True(await database.EndLeadershipAsync(store));
            await database.LoseLastCommitAsync(store, numberBeforeOpen: number);

            await using var second = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store));
            var ofSecond = second.Set("Item");
            var bySecond = await ofSecond.InsertAsync(Item(ofSecond, 2, 2));

            Assert.NotEqual(byFirst.Position, bySecond.Position);
            await ExpectRefusedAsync(first, bySecond.Position);
            await ExpectRefusedAsync(second, byFirst.Position);
        }
        finally
        {
            // The close reports the lost connection.
            await Record.ExceptionAsync(() => first.CloseAsync().AsTask());
        }
    }

    private static async Task ExpectRefusedAsync(ILatticeDatabase master, LatticePosition position)
    {
        var refused = await Assert.ThrowsAsync<LatticeException>(() => master.WaitForPositionAsync(position, TimeSpan.FromMilliseconds(100)).AsTask()
            .WaitAsync(TestWait.Bound));

        Assert.Equal(LatticeErrorEnum.HistoryMismatch, refused.Error);
    }
}
