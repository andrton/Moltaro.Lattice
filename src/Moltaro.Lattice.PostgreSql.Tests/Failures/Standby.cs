using System.Data;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// An asynchronous standby of one store. It receives the transactions of the store in their order and may be behind by
// any number of the last ones, so what it holds is the store as it was between two transactions (KeepAsync). A failover
// ends the sessions of the master and leaves the store with what the standby holds. A master or a session opened with
// another connection string than the one given here keeps its connections, which then meet the store of the standby.
// Its statements go over one connection of its own, one at a time, which a failover does not end.
internal sealed class Standby(string connectionString, string store) : IAsyncDisposable
{
    private static readonly string[] Tables = ["control", "receipts", "journal", "base", "base_position", "leadership", "leaderships"];

    private readonly NpgsqlConnection _connection =
        new(new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = "standby", Pooling = false }.ConnectionString);

    // For the master: names its sessions, so that a failover ends those of this store alone.
    public string ConnectionString { get; } =
        new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = store, Pooling = false }.ConnectionString;

    // The commits and the transactions of the base the standby holds.
    public (long Commits, long Base) Kept { get; private set; }

    public async Task KeepAsync()
    {
        var copies = Tables.Select(table => $"CREATE TABLE {store}_standby.{table} AS TABLE {store}.{table};");
        await ExecuteAsync($"""
            BEGIN ISOLATION LEVEL REPEATABLE READ;
            DROP SCHEMA IF EXISTS {store}_standby CASCADE;
            CREATE SCHEMA {store}_standby;
            {string.Concat(copies)}
            COMMIT
            """);
        Kept = await ReadAsync();
    }

    public async Task FailOverAsync()
    {
        await EndSessionsAsync();
        var copies = Tables.Select(table => $"DELETE FROM {store}.{table}; INSERT INTO {store}.{table} TABLE {store}_standby.{table};");
        await ExecuteAsync($"BEGIN; {string.Concat(copies)} COMMIT");
    }

    // The commits and the transactions of the base the store holds.
    public async Task<(long Commits, long Base)> ReadAsync()
    {
        await using var read = await CommandAsync(
            $"SELECT commits, (SELECT generation FROM {store}.base_position) FROM {store}.control");
        await using var reader = await read.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    // The position of the base with its state and every row, and the count of the transactions of the base.
    public async Task<(string Content, long Transactions)> ReadBaseAsync()
    {
        await using var read = await CommandAsync($"""
            SELECT concat(sequence, ' ', state, ' ', (SELECT array_agg(b ORDER BY b.root_id) FROM {store}.base b)), generation
            FROM {store}.base_position
            """);
        await using var reader = await read.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt64(1));
    }

    public Task EndSessionsAsync() => ExecuteAsync($"""
        SELECT pg_terminate_backend(pid, 10000) FROM pg_stat_activity
        WHERE application_name = '{store}' AND datname = current_database()
        """);

    // Every session of the master but the one that leads, which holds an advisory lock.
    public Task EndBaseSessionsAsync() => ExecuteAsync($"""
        SELECT pg_terminate_backend(pid, 10000) FROM pg_stat_activity
        WHERE application_name = '{store}' AND datname = current_database()
            AND pid NOT IN (SELECT pid FROM pg_locks WHERE locktype = 'advisory')
        """);

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private async Task ExecuteAsync(string sql)
    {
        await using var command = await CommandAsync(sql);
        await command.ExecuteNonQueryAsync();
    }

    // On the connection, which the first statement opens.
    private async Task<NpgsqlCommand> CommandAsync(string sql)
    {
        if (_connection.State == ConnectionState.Closed)
        {
            await SystemPort.AskAsync(() => _connection.OpenAsync());
        }

        return new NpgsqlCommand(sql, _connection);
    }
}
