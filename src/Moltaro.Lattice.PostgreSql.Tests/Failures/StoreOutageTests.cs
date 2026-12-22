using System.Diagnostics;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// While the PostgreSQL server cannot be reached, a Durable master keeps answering reads, and its writes wait
// for the server within the storage recovery wait. When the server returns in time they complete, each once;
// when it does not, a write that may have committed is reported uncertain, the others are refused, and the
// master faults. The proxy makes the server unreachable without touching it.
public sealed class StoreOutageTests(PostgreSqlDatabase database, ITestOutputHelper output) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task Writes_during_a_short_outage_wait_and_complete_once_the_server_returns()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using (var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, "short_outage")))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            proxy.Cut();
            var first = items.InsertAsync(Item(items, 2, 2)).AsTask();
            var second = items.UpsertAsync(Item(items, 2, 3)).AsTask();
            Assert.Equal(1, items.Get(Key(1))!.Get<int>("Quantity"));

            // The outage is real: give the writes time to find the server gone.
            await Task.WhenAny(first, Task.Delay(TimeSpan.FromMilliseconds(500)));
            Assert.False(first.IsCompleted);
            var returned = Stopwatch.StartNew();
            proxy.Restore();
            await first;
            output.WriteLine($"From the return of the server to the first completed write: {returned.Elapsed.TotalMilliseconds:F0} ms.");
            await second;
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.Equal(3, items.Get(Key(2))!.Get<int>("Quantity"));
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 3 }, await StoredAsync(database.ConnectionString, "short_outage"));
    }

    [PostgreSqlFact]
    public async Task A_retry_during_a_short_outage_waits_for_the_server_and_returns_the_result_of_the_original_write()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, "retry_outage"));
        var items = master.Set("Item");
        var original = await items.InsertAsync(Item(items, 1, 1));
        proxy.Cut();
        var retry = items.InsertAsync(Item(items, 1, 1), original.OperationId).AsTask();

        // The outage is real: give the lookup of the retry time to find the server gone.
        await Task.WhenAny(retry, Task.Delay(TimeSpan.FromMilliseconds(500)));
        Assert.False(retry.IsCompleted);
        proxy.Restore();
        Assert.Equal(original, await retry);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [PostgreSqlFact]
    public async Task Writes_during_an_outage_longer_than_the_recovery_wait_are_reported_uncertain_or_refused_and_run_at_most_once()
    {
        var ids = new List<LatticeOperationId>();
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using (var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, "long_outage",
            recovery: TimeSpan.FromSeconds(2), capture: ids.Add)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            proxy.Cut();

            // The second write changes the same item, so it waits for the first and is never sent with it.
            var uncertain = items.InsertAsync(Item(items, 2, 2)).AsTask();
            var refused = items.UpsertAsync(Item(items, 2, 3)).AsTask();
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, (await Assert.ThrowsAsync<LatticeException>(() => uncertain)).Error);
            Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => refused)).Error);
            Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
            proxy.Restore();
        }

        // Settled by its operation ID after the server returned: the uncertain write is stored at most once,
        // and the refused one never ran.
        await using var reopened = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = database.Provider("long_outage"),
        });
        var state = (await reopened.GetOperationStatusAsync(ids[1])).State;
        Assert.Contains(state, new[] { LatticeOperationStateEnum.Committed, LatticeOperationStateEnum.Unknown });
        var stored = reopened.Set("Item").Get(Key(2));
        Assert.Equal(state == LatticeOperationStateEnum.Committed, stored is not null);
        Assert.True(stored is null || stored.Get<int>("Quantity") == 2);
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await reopened.GetOperationStatusAsync(ids[2])).State);
    }
}
