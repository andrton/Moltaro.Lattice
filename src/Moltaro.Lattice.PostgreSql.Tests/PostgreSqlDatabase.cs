using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests;

// Each test class owns a distinct physical database. The configured database is only
// the administrative connection for creating and dropping it.
public sealed class PostgreSqlDatabase : IAsyncLifetime
{
    private readonly string _name = $"lattice_{Guid.NewGuid():N}";
    private static string? Administration => Environment.GetEnvironmentVariable("LATTICE_TEST_POSTGRES");
    public static bool Enabled => !string.IsNullOrWhiteSpace(Administration);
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
