using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Enumeration;
using Moltaro.Lattice.TestSupport.Options;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Persistence;

// A pass of a Durable master reopened from its store, the same for every provider: recovery keeps the number of each
// lifetime, and the master numbers what it inserts after them, so a pass beside inserts returns exactly the recovered
// entities, each once, and none it inserts. The inserts grow the primary index during the pass.
internal static class RecoveredPass
{
    private const int Recovered = 100;

    private const int InsertsPerStep = 2;

    // The first product the writer beside the pass inserts, above every product recovered.
    private const int FirstInserted = 10_000;

    public static async Task BesideInsertsAsync(ILatticePersistenceProvider provider)
    {
        await using (var created = await OpenAsync(provider, DurableSchema.Compile()))
        {
            var items = created.Set("Item");

            for (var product = 1; product <= Recovered; product++)
            {
                await items.InsertAsync(Item(items, product));
            }
        }

        await using var reopened = await OpenAsync(provider, schema: null);
        var stored = reopened.Set("Item");
        var inserted = FirstInserted;
        using var pass = stored.Enumerate().GetEnumerator();

        // One step for each entity recovered and one that ends, on a thread of its own, since a Durable write waits
        // for its store.
        var (returned, ended) = await OwnThread.Run(() => PassSteps.Take(pass, Recovered + 1, _ =>
        {
            for (var count = 0; count < InsertsPerStep; count++)
            {
                OwnThread.Wait(stored.InsertAsync(Item(stored, inserted++)));
            }
        }));

        var products = returned.Select(item => item.Get<int>("Product")).ToList();

        Assert.True(ended,
            $"The pass had not ended after {Recovered + 1} steps, one for each of the {Recovered} entities recovered and one more: " +
            $"it returned {products.Count(product => product < FirstInserted)} of them and {products.Count(product => product >= FirstInserted)} inserted after it began.");
        Assert.Equal(Enumerable.Range(1, Recovered), products.Order());
    }

    private static LatticeRecord Item(ILatticeSet items, int product) => new(items.EntityType)
    {
        ["Warehouse"] = 1,
        ["Product"] = product,
        ["Quantity"] = product,
    };

    private static Task<ILatticeDatabase> OpenAsync(ILatticePersistenceProvider provider, LatticeSchema? schema) =>
        LatticeDatabase.OpenAsync(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = provider, Schema = schema }).AsTask();
}
