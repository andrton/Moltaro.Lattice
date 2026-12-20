using Moltaro.Lattice.Access;
using Moltaro.Lattice.PostgreSql;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Samples.Hosting;

internal static class PostgreSqlSample
{
    public static async Task RunAsync(LatticeSchema schema)
    {
        var connectionString = Environment.GetEnvironmentVariable("LATTICE_SAMPLE_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Console.WriteLine("Skipping PostgreSQL because LATTICE_SAMPLE_POSTGRES is unset or blank.");
            Console.WriteLine("Set it to a connection string for a disposable database to run this sample.");
            return;
        }

        // The provider creates its own PostgreSQL schema. The Lattice schema describes the directory.
        var provider = new LatticePostgreSqlProvider(connectionString, "lattice_sample");
        var options = new LatticeDatabaseOptions { DatabaseName = "directory", PersistenceProvider = provider, Schema = schema };
        var ada = new User { Id = 1, Name = "Ada", Enabled = true };
        LatticeWriteResult write;
        using var original = new MemoryStream();
        await using (var first = await LatticeDatabase.OpenAsync(options))
        {
            // Upsert lets the sample run again against the same directory.
            write = await first.Set<User>().UpsertAsync(ada);
            first.Schema.Save(original);
        }

        // Closing the first master releases leadership. The next master loads the saved schema.
        await using var reopened = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = "directory",
            PersistenceProvider = provider,
        });
        using var loaded = new MemoryStream();
        reopened.Schema.Save(loaded);
        if (write.Position != reopened.Position || !original.ToArray().SequenceEqual(loaded.ToArray()))
        {
            throw new InvalidOperationException("Reopening changed the committed position or the directory schema.");
        }

        var user = reopened.Set<User>().Get(ada.Id);
        if (user?.Name != ada.Name)
        {
            throw new InvalidOperationException("The saved user was missing after reopen.");
        }

        // Check a retained result using just the ID. A repeat also needs the original input.
        var status = await reopened.GetOperationStatusAsync(write.OperationId);
        if (status.Result is not { } result || result.Position != write.Position)
        {
            throw new InvalidOperationException($"Could not confirm the original write. Its status is {status.State}.");
        }

        Console.WriteLine($"Reopened lattice_sample with {user.Name} at {result.Position}.");
    }
}
