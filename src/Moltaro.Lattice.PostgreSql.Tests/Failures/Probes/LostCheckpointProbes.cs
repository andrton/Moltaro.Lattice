using Moltaro.Lattice.Engine;
using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Probes of a failover to a standby that holds every commit of the master and lacks only the last transactions of its
// checkpoint, as when a store is written now and then. No write is lost: the journal of the standby has each of them.
// So whether the master goes on or faults, the next one has to hold them all.
public sealed class LostCheckpointProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlTheory]
    [InlineData("replaced")]
    [InlineData("deleted")]
    public async Task Every_write_survives_a_failover_that_lost_a_whole_checkpoint_and_no_commit(string change)
    {
        var store = $"lost_checkpoint_{change}";
        await using var standby = new Standby(database.ConnectionString, store);
        await ExpectStoredAsync(standby.ConnectionString, store, null, async (master, expected) =>
        {
            var items = master.Set("Item");
            if (change == "deleted")
            {
                await items.DeleteAsync(Key(1));
                expected.Remove(1);
            }
            else
            {
                await items.UpsertAsync(Item(items, 1, quantity: 2));
                expected[1] = 2;
            }

            await standby.KeepAsync();
            await master.CheckpointAsync();
            await standby.FailOverAsync();
        });
    }

    // The save of two items comes before the failover, and after it the save of the third, or with two only the move. The
    // client learns within a second that a connection it does not use has ended (KeepAlive), and opens another.
    [PostgreSqlTheory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Every_write_survives_a_failover_in_the_middle_of_a_checkpoint_that_lost_its_first_save_and_no_commit(int changed)
    {
        var store = $"lost_save_{changed}";
        await using var standby = new Standby(database.ConnectionString, store);
        var noticing = new NpgsqlConnectionStringBuilder(standby.ConnectionString) { KeepAlive = 1 }.ConnectionString;
        var failing = false;
        async Task FailOverAsync(CancellationToken token)
        {
            if (failing)
            {
                failing = false;
                await standby.FailOverAsync();
                await Task.Delay(TimeSpan.FromSeconds(3), token);
            }
        }

        await ExpectStoredAsync(noticing, store, FailOverAsync, async (master, expected) =>
        {
            var items = master.Set("Item");
            for (var product = 1; product <= changed; product++)
            {
                await items.UpsertAsync(Item(items, product, quantity: 2));
                expected[product] = 2;
            }

            await standby.KeepAsync();
            failing = true;
            await Record.ExceptionAsync(() => master.CheckpointAsync());
            Assert.False(failing, "The checkpoint did not reach the failover.");
        });
    }

    // Three items in the base; then what the test does, up to the failover; then another write and another checkpoint,
    // as far as the master still makes them; and then the next master.
    private async Task ExpectStoredAsync(string connectionString, string store, Func<CancellationToken, Task>? afterFirstSave,
        Func<EngineDatabase, Dictionary<int, int>, Task> failOver)
    {
        var expected = new Dictionary<int, int>();
        var master = EngineDatabase.Create(Options(connectionString, store, attempt: TestWait.Bound), new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            CheckpointBatchRoots = 2,
            BeforeCheckpointRemovals = afterFirstSave,
        });
        try
        {
            await master.OpenAsync();
            var items = master.Set("Item");
            for (var product = 1; product <= 3; product++)
            {
                await items.InsertAsync(Item(items, product, quantity: 1));
                expected[product] = 1;
            }

            await master.CheckpointAsync();
            await failOver(master, expected);

            if (await Record.ExceptionAsync(() => items.InsertAsync(Item(items, 4, quantity: 4)).AsTask()) is null)
            {
                expected[4] = 4;
            }

            // Either may fail: the first can meet the connection that ended, and a master that faulted saves nothing.
            await Record.ExceptionAsync(() => master.CheckpointAsync());
            await Record.ExceptionAsync(() => master.CheckpointAsync());
        }
        finally
        {
            await Record.ExceptionAsync(() => master.CloseAsync().AsTask());
        }

        Assert.Equal(expected, await StoredAsync(database.ConnectionString, store));
    }
}
