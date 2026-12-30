using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Connections.Breaker;

// Beside SessionSettingsTests: a value from the application's connection string is never replaced in silence
// (docs/guide/hosting.md), whichever setting it is, a value that means the pinned one is no conflict, and what a
// database sets by default changes nothing.
public sealed class GivenSettingProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The value is kept or the open is refused.
    [PostgreSqlTheory]
    [InlineData("synchronous_commit", "remote_apply")]
    [InlineData("synchronous_commit", "off")]
    [InlineData("search_path", "public")]
    public async Task A_value_of_the_connection_string_for_a_setting_the_provider_makes_is_kept_or_refused(string name, string value)
    {
        var store = $"given_{name}_{value}";
        await (await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store))).DisposeAsync();
        await RecordAsync(store, name);
        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Options = $"-c {name}={value}" }.ConnectionString;

        var refusal = await Record.ExceptionAsync(async () =>
        {
            await using var master = await LatticeDatabase.OpenAsync(Options(connection, store));
        });

        if (refusal is not null)
        {
            Assert.Equal(LatticeErrorEnum.InvalidConfiguration, Assert.IsType<LatticeException>(refusal).Error);
            return;
        }

        Assert.Equal(value, await QueryAsync($"SELECT value FROM public.given_settings WHERE store = '{store}' ORDER BY at DESC LIMIT 1"));
    }

    // Other spellings of the pinned values, as the server reads them.
    [PostgreSqlTheory]
    [InlineData("default_transaction_read_only", "false")]
    [InlineData("default_transaction_read_only", "0")]
    [InlineData("idle_session_timeout", "0ms")]
    [InlineData("statement_timeout", "0s")]
    [InlineData("default_transaction_isolation", @"READ\ COMMITTED")]
    public async Task Another_spelling_of_a_pinned_value_opens_the_store(string name, string value)
    {
        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Options = $"-c {name}={value}" }.ConnectionString;

        await using var master = await LatticeDatabase.OpenAsync(Options(connection, "spelled"));

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [PostgreSqlFact]
    public async Task A_database_whose_defaults_differ_from_the_pinned_settings_changes_nothing()
    {
        var name = new NpgsqlConnectionStringBuilder(database.ConnectionString).Database;
        var transactionTimeout = await SeenSettings.HasTransactionTimeoutAsync(database.ConnectionString);
        await (await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "database_store"))).DisposeAsync();
        await SeenSettings.WatchAsync(database.ConnectionString, "database_store");
        string[] settings = ["default_transaction_isolation = 'serializable'", "idle_session_timeout = '1s'", "statement_timeout = '1s'",
            "tcp_keepalives_idle = 7200", "tcp_user_timeout = 0"];
        foreach (var setting in settings)
        {
            await QueryAsync($"ALTER DATABASE {name} SET {setting}");
        }

        try
        {
            await using (var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "database_store", attempt: TestWait.Bound)))
            {
                var items = master.Set("Item");
                await items.InsertAsync(Item(items, 1, 1));
                Assert.True(await database.EndLeadershipAsync("database_store"));
                await items.InsertAsync(Item(items, 2, 2));
            }
        }
        finally
        {
            await QueryAsync($"ALTER DATABASE {name} RESET ALL");
        }

        var seen = await SeenSettings.ReadAsync(database.ConnectionString, "database_store");
        Assert.Contains(seen, row => row.At == "base");
        SeenSettings.AssertSeen(seen, SeenSettings.Pinned, transactionTimeout);
        SeenSettings.AssertSeen(seen, SeenSettings.TcpDefaults, transactionTimeout);
    }

    // From now on records the setting of every connection that commits the control row of the store.
    private Task<object?> RecordAsync(string store, string name) => QueryAsync($"""
        CREATE TABLE IF NOT EXISTS public.given_settings (at bigint GENERATED ALWAYS AS IDENTITY, store text, value text);
        CREATE FUNCTION public.record_{store}() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            INSERT INTO public.given_settings (store, value) VALUES ('{store}', current_setting('{name}'));
            RETURN NULL;
        END $$;
        CREATE TRIGGER record_given AFTER UPDATE ON {store}.control FOR EACH STATEMENT EXECUTE FUNCTION public.record_{store}();
        """);

    private async Task<object?> QueryAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
