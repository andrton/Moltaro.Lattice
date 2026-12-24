using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// An asynchronous standby of one store. It receives the transactions of the store in their order and may be behind by
// any number of the last ones, so what it holds is the store as it was between two transactions (KeepAsync). A failover
// ends the sessions of the master and leaves the store with what the standby holds. A master or a session opened with
// another connection string than the one given here keeps its connections, which then meet the store of the standby.
internal sealed class Standby(string connectionString, string store)
{
    private static readonly string[] Tables = ["control", "receipts", "journal", "base", "base_position", "leadership", "leaderships"];

    private readonly string _connectionString = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

    // For the master: names its sessions, so that a failover ends those of this store alone.
    public string ConnectionString { get; } =
        new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = store, Pooling = false }.ConnectionString;

    // The commits the standby holds, and the position of its base.
    public (long Commits, decimal Base) Kept { get; private set; }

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

    // The commits the store holds, and the position of its base.
    public async Task<(long Commits, decimal Base)> ReadAsync()
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var read = new NpgsqlCommand(
            $"SELECT commits, (SELECT sequence FROM {store}.base_position) FROM {store}.control", connection);
        await using var reader = await read.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetDecimal(1));
    }

    public Task EndSessionsAsync() => ExecuteAsync($"""
        SELECT pg_terminate_backend(pid, 10000) FROM pg_stat_activity
        WHERE application_name = '{store}' AND datname = current_database()
        """);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
