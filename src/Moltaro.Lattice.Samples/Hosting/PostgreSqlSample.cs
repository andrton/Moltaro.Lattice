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
        var options = new LatticeDatabaseOptions { PersistenceProvider = provider, Schema = schema };
        LatticePosition initial;
        using var original = new MemoryStream();
        await using (var first = await LatticeDatabase.OpenAsync(options))
        {
            initial = first.Position;
            first.Schema.Save(original);
        }

        // Closing the first master releases leadership. The next master loads the saved schema.
        await using var reopened = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            PersistenceProvider = provider,
        });
        using var loaded = new MemoryStream();
        reopened.Schema.Save(loaded);
        if (initial != reopened.Position || !original.ToArray().SequenceEqual(loaded.ToArray()))
        {
            throw new InvalidOperationException("Reopening changed the initial position or the saved directory schema.");
        }

        Console.WriteLine($"Reopened lattice_sample at {initial} with the same directory schema.");
    }
}
