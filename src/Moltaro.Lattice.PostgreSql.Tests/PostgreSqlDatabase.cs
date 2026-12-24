using System.Globalization;
using Moltaro.Lattice.TestSupport.Lanes;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests;

// Each test class owns a distinct physical database. The configured database is only
// the administrative connection for creating and dropping it.
public sealed class PostgreSqlDatabase : IAsyncLifetime
{
    // Creating or dropping a database waits for an immediate checkpoint, which syncs the files of every database of the
    // server to the disk. On a workstation busy with other containers that took up to 17 s for these tests alone, and
    // more than the minute of TestWait.Bound beside the tests of the whole solution.
    private static readonly TimeSpan CheckpointBound = TimeSpan.FromMinutes(5);

    private readonly string _name = $"lattice_{Guid.NewGuid():N}";

    public string ConnectionString { get; private set; } = null!;

    public LatticePostgreSqlProvider Provider(string schemaName) => new(ConnectionString, schemaName);

    internal static LatticePostgreSqlProvider At(Uri address) =>
        new($"Host=127.0.0.1;Port={address.Port};Username=test;Database=test;Timeout=30", "unreachable");

    public async ValueTask InitializeAsync()
    {
        if (PostgreSqlLane.ConnectionString is { } administration)
        {
            await ExecuteAsync($"CREATE DATABASE {_name}");
            ConnectionString = new NpgsqlConnectionStringBuilder(administration) { Database = _name }.ConnectionString;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (ConnectionString is not null)
        {
            await ExecuteAsync($"DROP DATABASE {_name} WITH (FORCE)");
        }
    }

    // The first key of the advisory lock that the provider takes for a store, "LATT"; the second is the OID of the
    // schema of the store, so the lock has two keys (objsubid 2).
    public const string StoreLockKey = "1279349844";

    // The granted lock of the store whose schema $1 names, in the database of the test class.
    private const string StoreLock = $"""
        pg_locks l JOIN pg_namespace n ON l.objid = n.oid
        WHERE l.locktype = 'advisory' AND l.classid = {StoreLockKey} AND l.objsubid = 2 AND l.granted
            AND n.nspname = $1 AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
        """;

    // True while a session holds the lock of the store whose schema $1 names.
    public const string StoreLockHeld = $"SELECT EXISTS (SELECT FROM {StoreLock})";

    // The same question with the schema written into it, for a client that sends no parameters.
    public static string StoreLockHeldOf(string schemaName) => StoreLockHeld.Replace("$1", $"'{schemaName}'", StringComparison.Ordinal);

    // Ends the session that holds the leadership of the store, as an administrator or a dropped network ends it
    // while the master lives, and waits until it has ended. True when there was such a session.
    public async Task<bool> EndLeadershipAsync(string schemaName)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var end = new NpgsqlCommand($"SELECT coalesce(bool_and(pg_terminate_backend(l.pid, 10000)), false) FROM {StoreLock}", connection);
        end.Parameters.AddWithValue(schemaName);
        return (bool)(await end.ExecuteScalarAsync())!;
    }

    public async Task<bool> StoreLockHeldAsync(string schemaName)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var held = new NpgsqlCommand(StoreLockHeld, connection);
        held.Parameters.AddWithValue(schemaName);
        return (bool)(await held.ExecuteScalarAsync())!;
    }

    // The backend of the session that holds the lock of the store whose schema is given: its process ID and the
    // time it started, which together name one connection of the server.
    public async Task<(int Pid, DateTime Started)> LeadershipBackendAsync(string schemaName)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var backend = new NpgsqlCommand(
            $"SELECT pid, backend_start FROM pg_stat_activity WHERE pid = (SELECT l.pid FROM {StoreLock})", connection);
        backend.Parameters.AddWithValue(schemaName);
        await using var reader = await backend.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), $"No session holds the lock of the store {schemaName}.");
        return (reader.GetInt32(0), reader.GetDateTime(1));
    }

    // The leadership number of the store, as the provider keeps it in its schema.
    public async Task<long> LeadershipNumberAsync(string schemaName)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var number = new NpgsqlCommand($"SELECT number FROM {schemaName}.leadership", connection);
        return (long)(await number.ExecuteScalarAsync())!;
    }

    // Makes the store the one a standby holds that did not receive the last commit: without its journal entry and
    // receipt, and with the counters before it. The last commit inserted one entity, which took one root ID. With the
    // number that the store had before its last open, the standby did not receive that open either.
    public async Task LoseLastCommitAsync(string schemaName, long? numberBeforeOpen = null)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var lose = new NpgsqlCommand($"""
            BEGIN;
            DELETE FROM {schemaName}.journal WHERE sequence = (SELECT sequence FROM {schemaName}.control);
            DELETE FROM {schemaName}.receipts WHERE sequence = (SELECT sequence FROM {schemaName}.control);
            UPDATE {schemaName}.control SET sequence = sequence - 1, last_root_id = last_root_id - 1, commits = commits - 1;
            UPDATE {schemaName}.leadership SET number = {numberBeforeOpen?.ToString(CultureInfo.InvariantCulture) ?? "number"};
            COMMIT
            """, connection);
        await lose.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlLane.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = (int)CheckpointBound.TotalSeconds };
        await command.ExecuteNonQueryAsync();
    }
}
