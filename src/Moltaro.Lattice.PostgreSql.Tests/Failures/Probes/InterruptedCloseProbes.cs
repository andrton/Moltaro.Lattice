using Moltaro.Lattice.Engine;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Probes of a failover in the middle of the last checkpoint, the one a close makes. No write and no check of the
// leadership comes after it, so its saves and its move alone find what the store lost. The client learns within a second
// that a connection it does not use has ended (KeepAlive), so the close goes on with a new one instead of failing with
// the old.
public sealed class InterruptedCloseProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The standby lacks the last commit and the saves after it, or a save alone, or nothing. A save holds two items: with one
    // changed item the only save follows the failover, with two it comes before and the move alone follows, and with three
    // there is a save on either side.
    [PostgreSqlTheory]
    [InlineData("commit", 1)]
    [InlineData("commit", 2)]
    [InlineData("save", 2)]
    [InlineData("save", 3)]
    [InlineData("nothing", 3)]
    public async Task A_close_interrupted_by_a_failover_ends_and_the_next_master_holds_what_the_standby_held(string lost, int changed)
    {
        var store = $"interrupted_close_{lost}_{changed}";
        await using var standby = new Standby(database.ConnectionString, store);
        var closing = false;
        var reached = false;
        async Task FailOverAsync(CancellationToken token)
        {
            if (closing)
            {
                reached = true;
                if (lost == "nothing")
                {
                    await standby.KeepAsync();
                }

                await standby.FailOverAsync();
                await Task.Delay(TimeSpan.FromSeconds(3), token);
            }
        }

        var expected = new Dictionary<int, int>();
        Exception? ended;
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = new LatticePostgreSqlProvider(
                new NpgsqlConnectionStringBuilder(standby.ConnectionString) { KeepAlive = 1 }.ConnectionString, store),
            Schema = DurableSchema.Compile(),
            PersistenceAttemptTimeout = TestWait.Bound,
            LeadershipCheckInterval = TimeSpan.FromDays(1),
            CheckpointAge = TimeSpan.FromDays(1),
        }, new EngineTestInputs { CheckpointBatchRoots = 2, BeforeCheckpointRemovals = FailOverAsync });
        try
        {
            await master.OpenAsync();
            var items = master.Set("Item");
            for (var product = 1; product <= 3; product++)
            {
                await items.InsertAsync(Item(items, product, quantity: 1));
                expected[product] = 1;
            }

            await master.CheckpointAsync(TestContext.Current.CancellationToken);
            for (var product = changed; product >= 1; product--)
            {
                if (lost == "commit" && product == 1)
                {
                    await standby.KeepAsync();
                }

                await items.UpsertAsync(Item(items, product, quantity: 2));
                expected[product] = lost == "commit" && product == 1 ? 1 : 2;
            }

            if (lost == "save")
            {
                await standby.KeepAsync();
            }
        }
        finally
        {
            // It reports that its session ended before it.
            closing = true;
            ended = await Record.ExceptionAsync(() => master.CloseAsync().AsTask().WaitAsync(TestWait.Bound));
        }

        Assert.False(ended is TimeoutException, "The close did not end.");
        Assert.True(reached, "The close did not come to the failover.");
        Assert.Equal(expected, await StoredAsync(database.ConnectionString, store));
    }
}
