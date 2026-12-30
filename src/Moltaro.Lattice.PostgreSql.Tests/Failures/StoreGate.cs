using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A transaction of the test, over a connection of its own, that holds a part of a store: a call that needs it waits on the server
// until the transaction ends.
internal sealed class StoreGate : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;

    private StoreGate(string connectionString)
    {
        _connection = new NpgsqlConnection(connectionString);
    }

    public static async Task<StoreGate> OpenAsync(string connectionString)
    {
        var gate = new StoreGate(connectionString);
        await SystemPort.AskAsync(() => gate._connection.OpenAsync(TestContext.Current.CancellationToken));
        return gate;
    }

    // Every read and write of the table waits.
    public Task HoldAsync(string table) => ExecuteAsync($"BEGIN; LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE");

    // Whoever locks or writes a row that the statement changes waits, while a read still sees the row as it was.
    public Task ChangeAsync(string statement) => ExecuteAsync($"BEGIN; {statement}");

    public Task ReleaseAsync() => ExecuteAsync("ROLLBACK");

    // Releases what is held, with the change made.
    public Task CommitAsync() => ExecuteAsync("COMMIT");

    // Until the call waits for the gate; returns its process. pg_locks is read anew each time, while pg_stat_activity would go on
    // showing this transaction what it first saw there.
    public async Task<int> UntilHeldAsync(Task call)
    {
        var process = 0;
        await using var held = new NpgsqlCommand(
            "SELECT pid FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid)) LIMIT 1", _connection);
        await Eventually.HoldsAsync(async token =>
        {
            process = await held.ExecuteScalarAsync(token) as int? ?? 0;
            return process != 0 || call.IsCompleted;
        }, "The call neither waited for the gate nor ended.");
        Assert.True(process != 0, "The call ended and did not wait for the gate.");
        return process;
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private async Task ExecuteAsync(string sql)
    {
        await using var command = new NpgsqlCommand(sql, _connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
