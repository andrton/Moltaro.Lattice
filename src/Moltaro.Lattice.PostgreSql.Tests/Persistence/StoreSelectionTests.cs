using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Persistence;

public sealed class StoreSelectionTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlTheory]
    [InlineData(10)]
    [InlineData(100)]
    public async Task One_pooled_session_reads_each_selected_store_independently_of_the_order_of_open(int count)
    {
        // Leadership uses a dedicated connection. Read the stored bytes independently
        // through a pool of one so a previous selection cannot hide a wrong schema. The
        // smallest size keeps its session, which Npgsql otherwise ends once it was idle for
        // ConnectionIdleLifetime: the opens between two reads can take longer than that.
        var settings = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Pooling = true,
            MinPoolSize = 1,
            MaxPoolSize = 1
        };
        await using var pool = NpgsqlDataSource.Create(settings.ConnectionString);
        var schema = DurableSchema.Compile();
        var stores = new Dictionary<string, (LatticePosition Position, byte[] Catalog)>();
        int? backend = null;

        for (var index = 0; index < count; index++)
        {
            var name = $"store_{count}_{index}";
            await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Schema = schema,
                PersistenceProvider = new LatticePostgreSqlProvider(settings.ConnectionString, name)
            });
            stores.Add(name, (master.Position, await ReadAsync(name)));
        }

        Assert.Distinct(stores.Values.Select(store => store.Position));
        foreach (var (name, original) in stores.Reverse())
        {
            await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceProvider = new LatticePostgreSqlProvider(settings.ConnectionString, name)
            });
            Assert.Equal(original.Position, master.Position);
            Assert.Equal(original.Catalog, await ReadAsync(name));
        }

        async Task<byte[]> ReadAsync(string name)
        {
            await using var connection = await pool.OpenConnectionAsync();
            backend ??= connection.ProcessID;
            Assert.Equal(backend.Value, connection.ProcessID);
            await using var command = new NpgsqlCommand($"SELECT data FROM \"{name}\".catalog", connection);
            return Assert.IsType<byte[]>(await command.ExecuteScalarAsync());
        }
    }
}
