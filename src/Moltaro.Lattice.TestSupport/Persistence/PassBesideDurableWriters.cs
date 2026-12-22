using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Persistence;

// A pass of a Durable master reopened from its store, the same for every provider, beside writers that never pause:
// each commits batches of inserts and deletes of its own warehouse, and one replaces the stable entities throughout.
// Recovery keeps the number of each lifetime, the replaces and deletes of the journal included, and the journal numbers
// what it inserts after them, so the pass returns each stable entity once, no key twice, and no insert begun after it
// began (docs/design/arena-protocol.md, "An enumeration"). It stops one step past one for each stable entity and each
// insert noted before it began. The store is created by the open given, or by the shared one, whose close saves the base.
internal static class PassBesideDurableWriters
{
    // Products 1 to Stable of warehouse 1, never deleted; the writers insert into warehouses 2 and above.
    private const int Stable = 100;

    private const int Writers = 3;

    private const int Inserts = 16;

    private const int Deletes = 8;

    private const int MostBatches = 100;

    public static async Task RunAsync(ILatticePersistenceProvider provider, Func<LatticeSchema, Task<ILatticeDatabase>>? create = null)
    {
        create ??= schema => DurableOpening.OpenAsync(provider, schema);

        // The journal or the base holds the stable entities replaced, and as many more inserted and deleted.
        await using (var created = await create(DurableSchema.Compile()))
        {
            var items = created.Set("Item");

            using (var batch = created.CreateWriteBatch())
            {
                for (var product = 1; product <= 2 * Stable; product++)
                {
                    batch.Insert(Item(items, 1, product, product));
                }

                await batch.CommitAsync();
            }

            using (var batch = created.CreateWriteBatch())
            {
                for (var product = 1; product <= Stable; product++)
                {
                    batch.Replace(Item(items, 1, product, -product));
                    batch.Delete(Item(items, 1, Stable + product, 0));
                }

                await batch.CommitAsync();
            }
        }

        await using var reopened = await DurableOpening.OpenAsync(provider);
        var stored = reopened.Set("Item");
        var submitted = new int[Writers];
        var stop = false;
        var writing = Task.WhenAll(Enumerable.Range(0, Writers)
            .Select(writer => OwnThread.Run(() => Write(reopened, writer, submitted, () => Volatile.Read(ref stop))))
            .Append(OwnThread.Run(() => Replace(stored, () => Volatile.Read(ref stop)))));

        var taking = OwnThread.Run(() =>
        {
            PublicationOrEnd(reopened, writing);

            using var pass = stored.Enumerate().GetEnumerator();

            // Noted after the pass took its mark: an insert noted later was prepared after it.
            var noted = new int[Writers];

            for (var writer = 0; writer < Writers; writer++)
            {
                noted[writer] = Volatile.Read(ref submitted[writer]);
            }

            var most = Stable + noted.Sum() + 1;
            var returned = new List<(int Warehouse, int Product)>();

            while (returned.Count < most)
            {
                PublicationOrEnd(reopened, writing);

                if (!pass.MoveNext())
                {
                    return (returned, noted, most, Ended: true);
                }

                returned.Add((pass.Current.Get<int>("Warehouse"), pass.Current.Get<int>("Product")));
            }

            return (returned, noted, most, Ended: false);
        });

        // The writers stop before a failure of the pass is reported.
        try
        {
            await Task.WhenAny(taking).WaitAsync(TestWait.Bound);
        }
        finally
        {
            Volatile.Write(ref stop, true);
        }

        await writing.WaitAsync(TestWait.Bound);

        var (keys, submittedThen, cap, ended) = await taking;
        var late = keys.Where(key => key.Warehouse > 1 && key.Product > submittedThen[key.Warehouse - 2]).ToList();

        Assert.True(ended, $"The pass had not ended after {cap} steps, one for each stable entity and each insert noted before it began, and one more.");
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, Stable), keys.Where(key => key.Warehouse == 1).Select(key => key.Product).Order());
        Assert.True(late.Count == 0, $"The pass returned {late.Count} entities inserted after it began, the first {late.FirstOrDefault()}.");
    }

    // Batches of inserts of new products of its warehouse and deletes of its earliest ones still present; the last
    // product of a batch is noted before the batch is submitted.
    private static void Write(ILatticeDatabase database, int writer, int[] submitted, Func<bool> stopped)
    {
        var items = database.Set("Item");
        var warehouse = writer + 2;
        var product = 0;
        var oldest = 1;

        for (var batches = 0; batches < MostBatches && !stopped(); batches++)
        {
            using var batch = database.CreateWriteBatch();

            for (var insert = 0; insert < Inserts; insert++)
            {
                batch.Insert(Item(items, warehouse, ++product, 0));
            }

            for (var delete = 0; delete < Deletes && oldest <= product - Inserts; delete++)
            {
                batch.Delete(Item(items, warehouse, oldest++, 0));
            }

            Volatile.Write(ref submitted[writer], product);
            OwnThread.Wait(batch.CommitAsync());
        }
    }

    private static void Replace(ILatticeSet items, Func<bool> stopped)
    {
        for (var replace = 1; replace <= MostBatches * Writers && !stopped(); replace++)
        {
            OwnThread.Wait(items.ReplaceAsync(Item(items, 1, 1 + (replace % Stable), replace)));
        }
    }

    // Waits until the master publishes once more, or the writers have stopped.
    private static void PublicationOrEnd(ILatticeDatabase database, Task writing)
    {
        var seen = database.Position;

        Assert.True(SpinWait.SpinUntil(() => !database.Position.Equals(seen) || writing.IsCompleted, TestWait.Bound),
            "The writers did not publish.");
    }

    private static LatticeRecord Item(ILatticeSet items, int warehouse, int product, int quantity) => new(items.EntityType)
    {
        ["Warehouse"] = warehouse,
        ["Product"] = product,
        ["Quantity"] = quantity,
    };
}
