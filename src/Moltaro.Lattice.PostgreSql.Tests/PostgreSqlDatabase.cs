using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests;

// Each test class owns a distinct physical database. The configured database is only
// the administrative connection for creating and dropping it.
public sealed class PostgreSqlDatabase : IAsyncLifetime
{
    private readonly string _name = $"lattice_{Guid.NewGuid():N}";
    private static string? Configured => Environment.GetEnvironmentVariable("LATTICE_TEST_POSTGRES");
    public static bool Enabled => !string.IsNullOrWhiteSpace(Configured);

    // Opening a connection is a wait of a test like any other, bounded by TestWait.Bound rather than by the 15
    // seconds Npgsql gives it: on a busy server a backend can take longer than that to start.
    private static string Administration =>
        new NpgsqlConnectionStringBuilder(Configured) { Timeout = (int)TestWait.Bound.TotalSeconds }.ConnectionString;

    public string ConnectionString { get; private set; } = null!;

    public LatticePostgreSqlProvider Provider(string schemaName) => new(ConnectionString, schemaName);

    internal static LatticePostgreSqlProvider At(Uri address) =>
        new($"Host=127.0.0.1;Port={address.Port};Username=test;Database=test;Timeout=30", "unreachable");

    public async ValueTask InitializeAsync()
    {
        if (Enabled)
        {
            await ExecuteAsync($"CREATE DATABASE {_name}");
            ConnectionString = new NpgsqlConnectionStringBuilder(Administration) { Database = _name }.ConnectionString;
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

    // Creating or dropping a database waits for an immediate checkpoint, which on a busy machine can outlast
    // the 30 seconds a command of Npgsql gets by default.
    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(Administration);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = (int)TestWait.Bound.TotalSeconds };
        await command.ExecuteNonQueryAsync();
    }
}
