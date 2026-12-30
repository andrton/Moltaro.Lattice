using System.Transactions;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

public sealed class StoreMetadataTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task Control_receipts_journal_and_base_are_persistent_and_separate_from_leadership_and_catalog()
    {
        var provider = database.Provider("durable_layout");
        var session = await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, default);
        await session.CloseAsync(default);
        await using var connection = await ConnectAsync();
        await using var layout = new NpgsqlCommand("""
            SELECT c.relname, c.relkind::text, c.relpersistence::text, string_agg(a.attname, ',' ORDER BY a.attnum)
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_attribute a ON c.oid = a.attrelid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE c.relnamespace = 'durable_layout'::regnamespace AND c.relkind IN ('r', 'p')
            GROUP BY c.oid ORDER BY c.relname
            """, connection);
        var tables = new List<(string, string, string, string)>();
        await using var reader = await layout.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tables.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        // The journal is partitioned by sequence; its first partition is created with it.
        Assert.Equal([
            ("base", "r", "p", "type_id,key,root_id,data"),
            ("base_position", "r", "p", "sequence,state,generation"),
            ("catalog", "r", "p", "data"),
            ("control", "r", "p", "sequence,last_root_id,admission_state,commits"),
            ("journal", "p", "p", "sequence,ordinal,operation_id,length,effects"),
            ("journal_0", "r", "p", "sequence,ordinal,operation_id,length,effects"),
            ("leadership", "r", "p", "number"),
            ("leaderships", "r", "p", "start_sequence,number"),
            ("receipts", "r", "p", "operation_id,generation,fingerprint,admitted_at,expires_at,sequence,outcome")
        ], tables);
    }

    [PostgreSqlFact]
    public async Task The_catalog_stays_unchanged_while_the_separate_leadership_number_advances()
    {
        var provider = database.Provider("metadata");
        byte[] catalog = [0, 1, 255];
        var first = await provider.OpenAsync(catalog, AnyCatalog.Accepted, 0, default);
        await first.CloseAsync(default);

        await using var connection = await ConnectAsync();
        await using var layout = new NpgsqlCommand("""
            SELECT table_name, column_name, data_type, is_nullable
            FROM information_schema.columns
            WHERE table_schema = 'metadata' AND table_name IN ('catalog', 'leadership')
            ORDER BY table_name, ordinal_position
            """, connection);
        var columns = new List<(string, string, string, string)>();
        await using (var reader = await layout.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                columns.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
        }

        Assert.Equal([("catalog", "data", "bytea", "NO"), ("leadership", "number", "bigint", "NO")], columns);
        await using var number = new NpgsqlCommand("SELECT number FROM metadata.leadership", connection);
        Assert.Equal(1L << 32, await number.ExecuteScalarAsync());

        var next = await provider.OpenAsync(new byte[] { 4 }, AnyCatalog.Accepted, 0, default);
        await next.CloseAsync(default);
        await using var state = new NpgsqlCommand("""
            SELECT data, number FROM metadata.catalog CROSS JOIN metadata.leadership
            """, connection);
        await using var row = await state.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(catalog, row.GetFieldValue<byte[]>(0));
        Assert.Equal(2L << 32, row.GetInt64(1));
        Assert.False(await row.ReadAsync());
    }

    [PostgreSqlFact]
    public async Task Quoted_names_select_exactly_one_schema_even_with_a_different_search_path_and_ambient_transaction()
    {
        // The path is a default of the database, which the provider overrides: it refuses one in the connection string.
        await SetSearchPathAsync("SET search_path = inventory, public");
        var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Pooling = true,
            Multiplexing = true,
            Enlist = true,
        };
        var first = database.Provider("inventory");
        var other = new LatticePostgreSqlProvider(settings.ConnectionString, " Inventory.\"west\"; ");
        var leader = await first.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, default);
        try
        {
            using (var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                var store = await other.OpenAsync(new byte[] { 2 }, AnyCatalog.Accepted, 0, default);
                await store.CloseAsync(default);
            }

            await using var connection = await ConnectAsync();
            await using var read = new NpgsqlCommand("""
                SELECT data FROM " Inventory.""west""; ".catalog
                """, connection);
            Assert.Equal(new byte[] { 2 }, Assert.IsType<byte[]>(await read.ExecuteScalarAsync()));
            var reopened = await other.OpenAsync(null, AnyCatalog.Accepted, 0, default);
            await reopened.CloseAsync(default);
        }
        finally
        {
            await leader.CloseAsync(default);
            await SetSearchPathAsync("RESET search_path");
        }
    }

    // For the sessions of the database of this class that begin after it.
    private async Task SetSearchPathAsync(string change)
    {
        await using var connection = await ConnectAsync();
        await using var command = new NpgsqlCommand($"ALTER DATABASE \"{connection.Database}\" {change}", connection);
        await command.ExecuteNonQueryAsync();
    }

    [PostgreSqlTheory]
    [InlineData("empty_schema", "DROP SCHEMA empty_schema CASCADE; CREATE SCHEMA empty_schema")]
    [InlineData("missing_catalog", "DROP TABLE missing_catalog.catalog")]
    [InlineData("missing_leader", "DROP TABLE missing_leader.leadership")]
    [InlineData("no_catalog", "DELETE FROM no_catalog.catalog")]
    [InlineData("no_leader", "DELETE FROM no_leader.leadership")]
    [InlineData("two_catalogs", "INSERT INTO two_catalogs.catalog SELECT * FROM two_catalogs.catalog")]
    [InlineData("two_leaders", "INSERT INTO two_leaders.leadership VALUES (2)")]
    [InlineData("overflow", "UPDATE overflow.leadership SET number = 9223372036854775807")]
    [InlineData("volatile_catalog", "ALTER TABLE volatile_catalog.catalog SET UNLOGGED")]
    [InlineData("wrong_type", "ALTER TABLE wrong_type.leadership ALTER COLUMN number TYPE numeric")]
    [InlineData("extra_column", "ALTER TABLE extra_column.catalog ADD COLUMN version integer")]
    public async Task An_incomplete_or_incompatible_store_is_never_reinitialized(string name, string damage)
    {
        await CheckDamageAsync(name, damage);
    }

    [PostgreSqlTheory]
    [InlineData("missing_control", "DROP TABLE missing_control.control")]
    [InlineData("no_control", "DELETE FROM no_control.control")]
    [InlineData("two_controls", "INSERT INTO two_controls.control SELECT * FROM two_controls.control")]
    [InlineData("missing_receipts", "DROP TABLE missing_receipts.receipts")]
    [InlineData("missing_journal", "DROP TABLE missing_journal.journal")]
    [InlineData("wrong_ticks", "ALTER TABLE wrong_ticks.receipts ALTER COLUMN expires_at TYPE numeric")]
    [InlineData("unbound_id", "ALTER TABLE unbound_id.receipts DROP CONSTRAINT receipts_pkey")]
    [InlineData("unbound_entry", "ALTER TABLE unbound_entry.journal DROP CONSTRAINT journal_pkey")]
    [InlineData("wrong_comparison", "ALTER TABLE wrong_comparison.receipts ALTER COLUMN operation_id TYPE text COLLATE \"POSIX\"")]
    [InlineData("missing_leaderships", "DROP TABLE IF EXISTS missing_leaderships.leaderships")]
    public Task Damaged_durable_metadata_cannot_be_replaced_on_reopen(string name, string damage) =>
        CheckDamageAsync(name, damage);

    [PostgreSqlTheory]
    [InlineData("volatile_partition", "ALTER TABLE volatile_partition.journal_0 SET UNLOGGED")]
    [InlineData("missing_base", "DROP TABLE missing_base.base")]
    [InlineData("unbound_base", "ALTER TABLE unbound_base.base DROP CONSTRAINT base_pkey")]
    [InlineData("volatile_base", "ALTER TABLE volatile_base.base SET UNLOGGED")]
    [InlineData("missing_position", "DROP TABLE missing_position.base_position")]
    [InlineData("no_position", "DELETE FROM no_position.base_position")]
    [InlineData("two_positions", "INSERT INTO two_positions.base_position SELECT * FROM two_positions.base_position")]
    [InlineData("position_past_head", "UPDATE position_past_head.base_position SET sequence = 1")]
    public Task A_damaged_base_or_journal_partition_cannot_be_replaced_on_reopen(string name, string damage) =>
        CheckDamageAsync(name, damage);

    private async Task CheckDamageAsync(string name, string damage)
    {
        var provider = database.Provider(name);
        var first = await provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, default);
        await first.CloseAsync(default);

        await using var connection = await ConnectAsync();
        await using var command = new NpgsqlCommand(damage, connection);
        await command.ExecuteNonQueryAsync();

        var failure = await Assert.ThrowsAsync<LatticeException>(async () =>
            await provider.OpenAsync(new byte[] { 2 }, AnyCatalog.Accepted, 0, default));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        var stillDamaged = await Assert.ThrowsAsync<LatticeException>(async () =>
            await provider.OpenAsync(null, AnyCatalog.Accepted, 0, default));
        Assert.Equal(LatticeErrorEnum.Unavailable, stillDamaged.Error);
    }

    [PostgreSqlFact]
    public async Task Damage_is_preserved_and_does_not_affect_another_store_in_the_same_database()
    {
        var damaged = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = DurableSchema.Compile(),
            PersistenceProvider = database.Provider("damaged"),
        };
        var healthy = database.Provider("healthy");
        await using var other = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = damaged.Schema,
            PersistenceProvider = healthy,
        });
        var originalPosition = other.Position;
        await using var original = await LatticeDatabase.OpenAsync(damaged);
        await original.CloseAsync();

        await using var connection = await ConnectAsync();
        await using var corrupt = new NpgsqlCommand("""
            UPDATE damaged.catalog SET data = set_byte(data, 0, get_byte(data, 0) # 1) RETURNING data
            """, connection);
        var bytes = Assert.IsType<byte[]>(await corrupt.ExecuteScalarAsync());
        var failure = await Assert.ThrowsAsync<LatticeException>(async () => await LatticeDatabase.OpenAsync(damaged));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);

        await using var read = new NpgsqlCommand("SELECT data FROM damaged.catalog", connection);
        Assert.Equal(bytes, Assert.IsType<byte[]>(await read.ExecuteScalarAsync()));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, other.State);
        await other.CloseAsync();
        await using var reopened = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = healthy });
        Assert.Equal(originalPosition, reopened.Position);
    }

    [PostgreSqlTheory]
    [InlineData("catalog")]
    [InlineData("leadership")]
    public async Task Inherited_rows_cannot_supply_metadata_missing_from_another_store(string table)
    {
        var inventory = database.Provider($"inventory_{table}");
        var orders = database.Provider($"orders_{table}");
        var first = await inventory.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, default);
        await first.CloseAsync(default);
        var other = await orders.OpenAsync(new byte[] { 2 }, AnyCatalog.Accepted, 0, default);
        await using var connection = await ConnectAsync();
        try
        {
            // Without ONLY, a read or update against inventory now reaches the one
            // row in orders, even though a different master owns that store.
            await using var damage = new NpgsqlCommand($"""
                DELETE FROM inventory_{table}.{table};
                ALTER TABLE orders_{table}.{table} INHERIT inventory_{table}.{table}
                """, connection);
            await damage.ExecuteNonQueryAsync();
            var failure = await Assert.ThrowsAsync<LatticeException>(async () =>
                await inventory.OpenAsync(new byte[] { 3 }, AnyCatalog.Accepted, 0, default));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }
        finally
        {
            await other.CloseAsync(default);
        }

        var linked = await Assert.ThrowsAsync<LatticeException>(async () => await orders.OpenAsync(null, AnyCatalog.Accepted, 0, default));
        Assert.Equal(LatticeErrorEnum.Unavailable, linked.Error);
        await using var repair = new NpgsqlCommand($"""
            ALTER TABLE orders_{table}.{table} NO INHERIT inventory_{table}.{table}
            """, connection);
        await repair.ExecuteNonQueryAsync();
        await using var number = new NpgsqlCommand($"SELECT number FROM orders_{table}.leadership", connection);
        Assert.Equal(1L << 32, await number.ExecuteScalarAsync());
        var reopened = await orders.OpenAsync(null, AnyCatalog.Accepted, 0, default);
        try
        {
            Assert.Equal(new byte[] { 2 }, reopened.Catalog.ToArray());
        }
        finally
        {
            await reopened.CloseAsync(default);
        }
    }

    private async Task<NpgsqlConnection> ConnectAsync()
    {
        var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        return connection;
    }
}
