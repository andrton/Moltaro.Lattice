using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Connections;

// The settings of each connection of a store as the server has them, read as SHOW reads them (current_setting) on
// that connection itself: a trigger records them whenever the connection commits the control row or saves the base.
// No other session can read the settings of a connection.
internal static class SeenSettings
{
    // What the provider's own reasoning assumes of every connection, and what it asks so that the server notices a
    // dead client, as SHOW prints them. transaction_timeout exists from PostgreSQL 17 on.
    public static readonly IReadOnlyDictionary<string, string> Pinned = new Dictionary<string, string>
    {
        ["default_transaction_isolation"] = "read committed",
        ["default_transaction_read_only"] = "off",
        ["idle_session_timeout"] = "0",
        ["idle_in_transaction_session_timeout"] = "0",
        ["statement_timeout"] = "0",
        ["transaction_timeout"] = "0",
        ["synchronous_commit"] = "on",
        ["search_path"] = "pg_catalog",
        ["client_min_messages"] = "warning",
    };

    public static readonly IReadOnlyDictionary<string, string> TcpDefaults = new Dictionary<string, string>
    {
        ["tcp_keepalives_idle"] = "5",
        ["tcp_keepalives_interval"] = "2",
        ["tcp_keepalives_count"] = "3",
        ["tcp_user_timeout"] = "10000",
    };

    // From now on records the settings of every connection that commits the control row or saves the base of the store.
    public static async Task WatchAsync(string connectionString, string store)
    {
        var names = string.Join(", ", Pinned.Keys.Concat(TcpDefaults.Keys).Select(name => $"'{name}'"));
        await using var connection = new NpgsqlConnection(connectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var watch = new NpgsqlCommand($"""
            CREATE TABLE IF NOT EXISTS public.seen_settings (store text, at text, pid integer, name text, value text);
            CREATE OR REPLACE FUNCTION public.record_settings() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
            BEGIN
                INSERT INTO public.seen_settings
                SELECT TG_TABLE_SCHEMA, TG_TABLE_NAME, pg_backend_pid(), n, current_setting(n, true)
                FROM unnest(ARRAY[{names}]) AS n;
                RETURN NULL;
            END $$;
            CREATE TRIGGER record_settings AFTER UPDATE ON {store}.control
                FOR EACH STATEMENT EXECUTE FUNCTION public.record_settings();
            CREATE TRIGGER record_settings AFTER INSERT ON {store}.base
                FOR EACH STATEMENT EXECUTE FUNCTION public.record_settings();
            """, connection);
        await watch.ExecuteNonQueryAsync();
    }

    // What was recorded for the store: by table and connection, each setting and its value; null for a setting the
    // server does not have.
    public static async Task<List<(string At, int Pid, string Name, string? Value)>> ReadAsync(string connectionString, string store)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var read = new NpgsqlCommand("SELECT at, pid, name, value FROM public.seen_settings WHERE store = $1", connection);
        read.Parameters.AddWithValue(store);
        await using var reader = await read.ExecuteReaderAsync();
        var seen = new List<(string, int, string, string?)>();
        while (await reader.ReadAsync())
        {
            seen.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return seen;
    }

    // Whether the server has transaction_timeout, which exists from PostgreSQL 17 on.
    public static async Task<bool> HasTransactionTimeoutAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        return connection.PostgreSqlVersion.Major >= 17;
    }

    public static void AssertSeen(
        IEnumerable<(string At, int Pid, string Name, string? Value)> seen, IReadOnlyDictionary<string, string> expected,
        bool transactionTimeout)
    {
        foreach (var (at, pid, name, value) in seen)
        {
            if (!expected.TryGetValue(name, out var wanted))
            {
                continue;
            }

            var shown = name == "transaction_timeout" && !transactionTimeout ? null : wanted;
            Assert.True(shown == value, $"The connection {pid} that wrote {at} has {name} = {value ?? "none"}, not {shown ?? "none"}.");
        }
    }
}
