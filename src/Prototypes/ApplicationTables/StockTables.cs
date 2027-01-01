using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace ApplicationTables;

// The application's tables and its own SQL. Nothing here knows Lattice, except that a change leaves a mark.
internal sealed class StockTables(NpgsqlDataSource source, NpgsqlDataSource control, bool checkVersion)
{
    public const string Channel = "stock_change";

    public NpgsqlDataSource Source => source;

    public async Task CreateAsync(int products)
    {
        await using var command = source.CreateCommand($"""
            DROP SCHEMA IF EXISTS stock CASCADE;
            CREATE SCHEMA stock;
            CREATE TABLE stock.balance (id text PRIMARY KEY, product text NOT NULL, quantity bigint NOT NULL, row_version bigint NOT NULL);
            CREATE TABLE stock.entry (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, balance_id text NOT NULL, quantity bigint NOT NULL);
            CREATE TABLE stock.change_mark (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, keys text[] NOT NULL);
            INSERT INTO stock.balance SELECT 'p' || p || '/' || place, 'p' || p, 20, 1 FROM generate_series(1, {products}) p, unnest(ARRAY['A', 'B']) place;
            INSERT INTO stock.entry (balance_id, quantity) SELECT id, quantity FROM stock.balance;
            ANALYZE;
            """);
        await command.ExecuteNonQueryAsync();
    }

    // Writes the new balances, their ledger entries and the mark in one transaction. The ID of the mark, or null
    // when a balance no longer has the version the calculation read: then nothing is written.
    public async Task<long?> SaveAsync(IReadOnlyList<(StockBalance Read, long Change)> changes, Func<Task> beforeCommit)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var (read, change) in changes.OrderBy(change => change.Read.Id, StringComparer.Ordinal))
        {
            var version = checkVersion ? " AND row_version = $3" : " AND $3 > 0";
            Add(batch, $"UPDATE stock.balance SET quantity = $2, row_version = row_version + 1 WHERE id = $1{version}",
                read.Id, read.Quantity + change, read.RowVersion);
        }

        foreach (var (read, change) in changes)
        {
            Add(batch, "INSERT INTO stock.entry (balance_id, quantity) VALUES ($1, $2)", read.Id, change);
        }

        Add(batch, "INSERT INTO stock.change_mark (keys) VALUES ($1) RETURNING id", (object)changes.Select(change => change.Read.Id).ToArray());
        Add(batch, $"NOTIFY {Channel}");

        long mark;
        await using (var reader = await batch.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            mark = reader.GetInt64(0);
        }

        if (Enumerable.Range(0, changes.Count).Any(index => batch.BatchCommands[index].RecordsAffected != 1))
        {
            await transaction.RollbackAsync();
            return null;
        }

        await beforeCommit();
        await transaction.CommitAsync();
        return mark;
    }

    // Reads the given balances, or all of them, together with every mark, as the database had them at one moment.
    public async Task<(List<long> Marks, List<StockBalance> Balances)> SnapshotAsync(bool all, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var marks = new List<long>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand("SELECT id, keys FROM stock.change_mark", connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                marks.Add(reader.GetInt64(0));
                keys.UnionWith(reader.GetFieldValue<string[]>(1));
            }
        }

        var balances = all || keys.Count > 0
            ? await ReadAsync(connection, transaction, all ? null : [.. keys], cancellationToken)
            : [];
        return (marks, balances);
    }

    // Every balance, read by the audit.
    public async Task<List<StockBalance>> ReadAllAsync()
    {
        await using var connection = await control.OpenConnectionAsync();
        return await ReadAsync(connection, null, null, CancellationToken.None);
    }

    public async Task<List<StockBalance>> ReadAsync(string[] keys)
    {
        await using var connection = await source.OpenConnectionAsync();
        return await ReadAsync(connection, null, keys, CancellationToken.None);
    }

    public async Task RemoveMarksAsync(List<long> marks, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand("DELETE FROM stock.change_mark WHERE id = ANY($1)");
        command.Parameters.AddWithValue(marks.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Balances that differ from the sum of their entries, negative balances, and marks nobody has read.
    public async Task<(long Wrong, long Negative, long Marks)> AuditAsync()
    {
        await using var command = control.CreateCommand("""
            SELECT (SELECT count(*) FROM stock.balance b WHERE quantity <> (SELECT sum(quantity) FROM stock.entry e WHERE e.balance_id = b.id)),
                   (SELECT count(*) FROM stock.balance WHERE quantity < 0),
                   (SELECT count(*) FROM stock.change_mark)
            """);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    public Task IndexEntriesAsync() => control.CreateCommand("CREATE INDEX IF NOT EXISTS entry_balance ON stock.entry (balance_id)").ExecuteNonQueryAsync();

    // Ends one connection of a node or of the master at random, whatever it is doing.
    public async Task EndConnectionAsync()
    {
        await using var command = control.CreateCommand("""
            SELECT pg_terminate_backend(pid) FROM pg_stat_activity
            WHERE application_name = 'stock' AND pid <> pg_backend_pid() ORDER BY random() LIMIT 1
            """);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<StockBalance>> ReadAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string[]? keys, CancellationToken cancellationToken)
    {
        var balances = new List<StockBalance>();
        await using var command = new NpgsqlCommand(
            $"SELECT id, product, quantity, row_version FROM stock.balance{(keys is null ? "" : " WHERE id = ANY($1)")}", connection, transaction);
        if (keys is not null)
        {
            command.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, keys);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            balances.Add(new StockBalance
            {
                Id = reader.GetString(0),
                Product = reader.GetString(1),
                Quantity = reader.GetInt64(2),
                RowVersion = reader.GetInt64(3),
            });
        }

        return balances;
    }

    private static void Add(NpgsqlBatch batch, string sql, params object[] values)
    {
        var command = new NpgsqlBatchCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.AddWithValue(value);
        }

        batch.BatchCommands.Add(command);
    }
}
