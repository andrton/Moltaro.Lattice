using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A master whose leadership session is ended from outside while its process lives: it takes the store back
// when the leadership number is still its own, and otherwise faults and stops answering. It commits nothing
// after another master took the store, and notices within the check interval even when nobody writes.
public sealed class LeadershipTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);

    [PostgreSqlFact]
    public async Task A_master_whose_session_was_ended_takes_the_store_back_and_goes_on()
    {
        await using var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "taken_back"));
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        Assert.True(await database.EndLeadershipAsync("taken_back"));

        Assert.Equal(2ul, Sequence((await items.InsertAsync(Item(items, 2, 2))).Position));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        await DurableOpening.RefusedAsync(database.Provider("taken_back"), "taken_back");
    }

    [PostgreSqlFact]
    public async Task With_nobody_writing_a_master_whose_session_was_ended_takes_the_store_back_within_the_check_interval()
    {
        await using var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "idle_taken_back",
            interval: Interval));
        Assert.True(await database.EndLeadershipAsync("idle_taken_back"));

        await Eventually.HoldsAsync(_ => database.StoreLockHeldAsync("idle_taken_back"), "The master did not take its store back.");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
    }

    [PostgreSqlFact]
    public async Task With_nobody_writing_a_master_faults_once_another_master_took_its_store_and_commits_nothing_after()
    {
        var ids = new List<LatticeOperationId>();
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var first = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, "taken",
            interval: Interval, capture: ids.Add));
        var items = first.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));

        // The first master connects again only once the second has taken the store, so that it cannot take
        // its own leadership back first.
        proxy.Refuse();
        Assert.True(await database.EndLeadershipAsync("taken"));
        await using (var second = await OpenWhenFreeAsync("taken"))
        {
            var others = second.Set("Item");
            await others.InsertAsync(Item(others, 2, 2));
            proxy.Restore();

            await Eventually.HoldsAsync(() => first.State == LatticeDatabaseStateEnum.Faulted,
                "The first master did not notice that another master took its store.");
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => items.Get(Key(1))).Error);
            var refused = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 3, 3)).AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, second.State);
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2 }, await StoredAsync(database.ConnectionString, "taken"));
    }

    [PostgreSqlFact]
    public async Task A_master_whose_store_another_master_took_and_gave_up_faults_at_its_next_write_and_that_write_never_commits()
    {
        var ids = new List<LatticeOperationId>();
        await using (var first = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "given_up", capture: ids.Add)))
        {
            var items = first.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            Assert.True(await database.EndLeadershipAsync("given_up"));
            await using (await OpenWhenFreeAsync("given_up"))
            {
            }

            var write = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 2, 2)).AsTask());
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, write.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Faulted, first.State);
        }

        await using var reopened = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = database.Provider("given_up"),
        });
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await reopened.GetOperationStatusAsync(ids[1])).State);
        Assert.Null(reopened.Set("Item").Get(Key(2)));
    }

    // The master has not noticed the end of its session yet when it releases the leadership.
    [PostgreSqlFact]
    public async Task A_master_that_closes_right_after_its_session_was_ended_reports_Unavailable_and_leaves_its_writes_in_a_free_store()
    {
        var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "ended_at_close"));
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        Assert.True(await database.EndLeadershipAsync("ended_at_close"));

        var failure = await Assert.ThrowsAsync<LatticeException>(() => master.CloseAsync().AsTask().WaitAsync(TestWait.Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        Assert.Equal(new Dictionary<int, int> { [1] = 1 }, await StoredAsync(database.ConnectionString, "ended_at_close"));
    }

    private static ulong Sequence(LatticePosition position) => TestSupport.Positions.PositionSequence.Of(position);

    // Another master opens the store as soon as the ended session has let it go.
    private async Task<ILatticeDatabase> OpenWhenFreeAsync(string store)
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        while (true)
        {
            try
            {
                return await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
                {
                    DatabaseName = TestOptions.DatabaseName,
                    PersistenceProvider = database.Provider(store),
                    LeadershipCheckInterval = TimeSpan.FromDays(1),
                }, limit.Token);
            }
            catch (LatticeException error) when (error.Error == LatticeErrorEnum.Unavailable)
            {
                await Task.Delay(10, limit.Token);
            }
        }
    }
}
