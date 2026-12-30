using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Connections;

// Every connection of a store has the settings the provider's reasoning assumes, whatever the role or the database
// sets by default, and asks the server to notice a dead client. A value from the application's connection string is
// never replaced in silence: a TCP setting keeps it, and a pinned setting that it contradicts is refused at open.
public sealed class SessionSettingsTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task Every_connection_of_a_store_has_the_pinned_settings_and_the_TCP_defaults()
    {
        await (await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "shown"))).DisposeAsync();
        await SeenSettings.WatchAsync(database.ConnectionString, "shown");

        // The open commits on the connection of the store, the write after the end of that connection on a new
        // one, and the close saves the base on the connection of its maintenance. A close whose save fails goes on
        // without the base, so the save has the bound of a wait for its connection.
        await using (var master = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, "shown", attempt: TestWait.Bound)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            Assert.True(await database.EndLeadershipAsync("shown"));
            await items.InsertAsync(Item(items, 2, 2));
        }

        var seen = await SeenSettings.ReadAsync(database.ConnectionString, "shown");
        Assert.True(seen.Where(row => row.At == "control").Select(row => row.Pid).Distinct().Count() >= 2,
            "The store was not written on a second connection.");
        Assert.Contains(seen, row => row.At == "base");
        var transactionTimeout = await SeenSettings.HasTransactionTimeoutAsync(database.ConnectionString);
        SeenSettings.AssertSeen(seen, SeenSettings.Pinned, transactionTimeout);
        SeenSettings.AssertSeen(seen, SeenSettings.TcpDefaults, transactionTimeout);
    }

    [PostgreSqlFact]
    public async Task A_TCP_setting_of_the_connection_string_keeps_the_application_value()
    {
        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Options = "-c tcp_keepalives_idle=30 -c tcp_keepalives_interval=7 -c tcp_keepalives_count=4 -c tcp_user_timeout=20000",
        }.ConnectionString;
        await (await LatticeDatabase.OpenAsync(Options(connection, "own_tcp"))).DisposeAsync();
        await SeenSettings.WatchAsync(database.ConnectionString, "own_tcp");

        await using (var master = await LatticeDatabase.OpenAsync(Options(connection, "own_tcp", attempt: TestWait.Bound)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
        }

        var seen = await SeenSettings.ReadAsync(database.ConnectionString, "own_tcp");
        Assert.Contains(seen, row => row.At == "base");
        var transactionTimeout = await SeenSettings.HasTransactionTimeoutAsync(database.ConnectionString);
        SeenSettings.AssertSeen(seen, SeenSettings.Pinned, transactionTimeout);
        SeenSettings.AssertSeen(seen, new Dictionary<string, string>
        {
            ["tcp_keepalives_idle"] = "30",
            ["tcp_keepalives_interval"] = "7",
            ["tcp_keepalives_count"] = "4",
            ["tcp_user_timeout"] = "20000",
        }, transactionTimeout);
    }

    public static TheoryData<string, string> Conflicts => new()
    {
        { "default_transaction_isolation", "serializable" },
        { "default_transaction_read_only", "on" },
        { "idle_session_timeout", "60000" },
        { "idle_in_transaction_session_timeout", "60000" },
        { "statement_timeout", "60000" },
        { "transaction_timeout", "60000" },
        { "client_min_messages", "error" },
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Conflicts))]
    public async Task A_pinned_setting_that_the_connection_string_contradicts_is_refused_at_open_with_InvalidConfiguration(string name, string value)
    {
        if (name == "transaction_timeout" && !await SeenSettings.HasTransactionTimeoutAsync(database.ConnectionString))
        {
            Assert.Skip("The server has no transaction_timeout: it exists from PostgreSQL 17 on.");
        }

        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Options = $"-c {name}={value}" }.ConnectionString;

        var refusal = await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(Options(connection, $"pinned_{name}")).AsTask());

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, refusal.Error);
    }

    // Npgsql has a keyword of its own for the search path, which is the same setting of the server.
    [PostgreSqlTheory]
    [InlineData("public", false)]
    [InlineData("pg_catalog", true)]
    public async Task The_Search_Path_of_the_connection_string_is_accepted_at_the_pinned_value_and_refused_by_name_at_any_other(
        string value, bool accepted)
    {
        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { SearchPath = value }.ConnectionString;

        var refusal = await Record.ExceptionAsync(async () =>
            await (await LatticeDatabase.OpenAsync(Options(connection, $"path_{value}"))).DisposeAsync());

        if (accepted)
        {
            Assert.Null(refusal);
            return;
        }

        var failure = Assert.IsType<LatticeException>(refusal);
        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        Assert.Contains("search_path", failure.Message, StringComparison.Ordinal);
    }

    // Each pinned setting at its pinned value, a space escaped as the server reads the options.
    public static TheoryData<string, string> Agreements => new()
    {
        { "default_transaction_isolation", @"read\ committed" },
        { "default_transaction_read_only", "off" },
        { "idle_session_timeout", "0" },
        { "idle_in_transaction_session_timeout", "0" },
        { "statement_timeout", "0" },
        { "transaction_timeout", "0" },
        { "synchronous_commit", "on" },
        { "search_path", "pg_catalog" },
        { "client_min_messages", "warning" },
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Agreements))]
    public async Task A_pinned_setting_that_the_connection_string_sets_to_its_pinned_value_opens_the_store(string name, string value)
    {
        if (name == "transaction_timeout" && !await SeenSettings.HasTransactionTimeoutAsync(database.ConnectionString))
        {
            Assert.Skip("The server has no transaction_timeout: it exists from PostgreSQL 17 on.");
        }

        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Options = $"-c {name}={value}" }.ConnectionString;

        await using var master = await LatticeDatabase.OpenAsync(Options(connection, $"agreed_{name}"));
        var items = master.Set("Item");

        Assert.True((await items.InsertAsync(Item(items, 1, 1))).Changed);
    }

    [PostgreSqlFact]
    public async Task A_role_whose_defaults_differ_from_the_pinned_settings_changes_nothing()
    {
        var role = $"lattice_{Guid.NewGuid():N}";
        var transactionTimeout = await SeenSettings.HasTransactionTimeoutAsync(database.ConnectionString);
        var server = new NpgsqlConnectionStringBuilder(database.ConnectionString);
        await AdministerAsync($"""
            CREATE ROLE {role} LOGIN PASSWORD '{role}';
            GRANT CREATE, CONNECT ON DATABASE {server.Database} TO {role};
            ALTER ROLE {role} SET default_transaction_isolation = 'repeatable read';
            ALTER ROLE {role} SET default_transaction_read_only = on;
            ALTER ROLE {role} SET idle_session_timeout = '1s';
            ALTER ROLE {role} SET idle_in_transaction_session_timeout = '1s';
            ALTER ROLE {role} SET statement_timeout = '1s';
            ALTER ROLE {role} SET synchronous_commit = off;
            ALTER ROLE {role} SET search_path = public;
            ALTER ROLE {role} SET client_min_messages = error;
            {(transactionTimeout ? $"ALTER ROLE {role} SET transaction_timeout = '1s';" : "")}
            """);
        server.Username = role;
        server.Password = role;
        var connection = server.ConnectionString;
        try
        {
            await using (var master = await LatticeDatabase.OpenAsync(Options(connection, "role_store")))
            {
                await SeenSettings.WatchAsync(database.ConnectionString, "role_store");
                var items = master.Set("Item");
                await items.InsertAsync(Item(items, 1, 1));
                var holder = await database.LeadershipBackendAsync("role_store");

                // Idle for longer than the role's idle_session_timeout, which only the server measures.
                await Task.Delay(TimeSpan.FromSeconds(3));
                Assert.Equal(holder, await database.LeadershipBackendAsync("role_store"));
                await items.InsertAsync(Item(items, 2, 2));
            }

            var seen = await SeenSettings.ReadAsync(database.ConnectionString, "role_store");
            Assert.Contains(seen, row => row.At == "control");
            SeenSettings.AssertSeen(seen, SeenSettings.Pinned, transactionTimeout);
        }
        finally
        {
            await AdministerAsync($"REASSIGN OWNED BY {role} TO CURRENT_USER; DROP OWNED BY {role}; DROP ROLE {role};");
        }
    }

    private async Task AdministerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
