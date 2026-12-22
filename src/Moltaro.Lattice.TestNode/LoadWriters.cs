using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Lanes;
using Moltaro.Lattice.TestSupport.Options;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.TestNode;

// Writes under load until the parent kills the process: several writers insert items of their own products,
// one after another, while checkpoints run in the background; each acknowledged product is reported on stdout
// at once, so the parent knows every write that succeeded before the kill.
internal static class LoadWriters
{
    public const int Writers = 4;

    public static async Task RunAsync(string store)
    {
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = DurableSchema.Compile(),
            PersistenceProvider = new Moltaro.Lattice.PostgreSql.LatticePostgreSqlProvider(
                Environment.GetEnvironmentVariable(PostgreSqlLane.Variable)!, store),
            CheckpointJournalBytes = 4096,
        });
        var items = master.Set("Item");
        await Task.WhenAll(Enumerable.Range(1, Writers).Select(writer => WriteAsync(items, writer)));
    }

    private static async Task WriteAsync(ILatticeSet items, int writer)
    {
        for (var product = writer; ; product += Writers)
        {
            await items.InsertAsync(new LatticeRecord(items.EntityType)
            {
                ["Warehouse"] = 1,
                ["Product"] = product,
                ["Quantity"] = product,
            });
            Console.WriteLine(product);
        }
    }
}
