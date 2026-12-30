using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A caller's token ends the caller's wait and never the connection that holds the store: after a read of a receipt
// whose token fired in flight, the next write commits on the same backend, without a reconnect. The read is held in
// flight by a lock on the receipts that another connection holds, and the connection of the store is named by its
// backend (PostgreSqlDatabase.LeadershipBackendAsync).
public sealed class CancelledCallerTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // Far above the time a read is held, so that only the caller's token can end its wait before the release.
    private static readonly TimeSpan Patience = TimeSpan.FromHours(1);

    [PostgreSqlFact]
    public async Task A_status_request_cancelled_in_flight_leaves_the_connection_of_the_store_and_the_next_write_commits_on_it()
    {
        var ids = new List<LatticeOperationId>();
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, "cancelled_status", capture: ids.Add, attempt: Patience));
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        var leader = await database.LeadershipBackendAsync("cancelled_status");

        await using var holder = await LockReceiptsAsync("cancelled_status");
        using var cancel = new CancellationTokenSource();
        var status = master.GetOperationStatusAsync(ids[0], cancel.Token).AsTask();
        await BlockedAsync(holder, leader.Pid);

        // While the token fires no new connection reaches the server, so that a cancel request the driver may send
        // does not end the read on the server's side. The claim is unchanged: the proxy never touches the open
        // connection of the store, and the token alone must not end it.
        proxy.Refuse();
        await cancel.CancelAsync();

        // The caller stops waiting while its read is still held.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => status.WaitAsync(TestWait.Bound));

        proxy.Restore();
        await ReleaseAsync(holder);
        await items.InsertAsync(Item(items, 2, 2));

        Assert.Equal(leader, await database.LeadershipBackendAsync("cancelled_status"));
    }

    [PostgreSqlFact]
    public async Task A_repeat_cancelled_while_it_reads_its_receipt_leaves_the_connection_of_the_store_and_the_next_write_commits_on_it()
    {
        var ids = new List<LatticeOperationId>();
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, "cancelled_repeat", capture: ids.Add, attempt: Patience));
        var items = master.Set("Item");
        await items.InsertAsync(Item(items, 1, 1));
        var leader = await database.LeadershipBackendAsync("cancelled_repeat");

        await using var holder = await LockReceiptsAsync("cancelled_repeat");
        using var cancel = new CancellationTokenSource();
        var repeat = items.InsertAsync(Item(items, 1, 1), ids[0], cancel.Token).AsTask();
        await BlockedAsync(holder, leader.Pid);

        // As in the test above, no new connection reaches the server while the token fires.
        proxy.Refuse();
        await cancel.CancelAsync();
        proxy.Restore();
        await ReleaseAsync(holder);

        // The repeat ends by its cancellation, or with the answer of the write it repeats.
        var ended = await Record.ExceptionAsync(() => repeat.WaitAsync(TestWait.Bound));
        Assert.True(ended is null or OperationCanceledException, $"The repeat ended with {ended}.");
        await items.InsertAsync(Item(items, 2, 2));

        Assert.Equal(leader, await database.LeadershipBackendAsync("cancelled_repeat"));
    }

    // A connection whose open transaction holds the receipts of the store, which every read of a receipt waits for.
    private async Task<NpgsqlConnection> LockReceiptsAsync(string store)
    {
        var holder = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => holder.OpenAsync());
        await using var take = new NpgsqlCommand($"BEGIN; LOCK TABLE {store}.receipts IN ACCESS EXCLUSIVE MODE", holder);
        await take.ExecuteNonQueryAsync();
        return holder;
    }

    private static async Task ReleaseAsync(NpgsqlConnection holder)
    {
        await using var release = new NpgsqlCommand("ROLLBACK", holder);
        await release.ExecuteNonQueryAsync();
    }

    // Until the backend of the store waits for the lock that the holder holds.
    private async Task BlockedAsync(NpgsqlConnection holder, int backend)
    {
        await using var observer = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => observer.OpenAsync());
        await using var blocked = new NpgsqlCommand("SELECT $1 = ANY(pg_blocking_pids($2))", observer);
        blocked.Parameters.AddWithValue(holder.ProcessID);
        blocked.Parameters.AddWithValue(backend);
        await Eventually.HoldsAsync(async token => await blocked.ExecuteScalarAsync(token) is true,
            "The read of the receipt did not wait for the lock on the receipts.");
    }
}
