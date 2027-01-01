using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Measurements.Scenarios.Writes;
using Moltaro.Lattice.Measurements.Sides;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes.Members;

// What one write batch of many products of a ProductCatalog with its three indexes takes, in memory and in time. The batch
// replaces products that lie evenly over the catalog, and changes either only their price or also 5 of 20 words and 4 of 15
// characteristics of each; or it inserts products the catalog does not have, which another batch deletes before the next.
// - The memory: what the budget of the instance is charged above the rest at the peak of the batch, from its first member to
//   its publication; and the prepared blocks of the arena while its commit is held (HeldPersistence), its new roots and the
//   nodes reserved for its indexes. The database is brought to rest before the batch. The budget is charged for the arena by
//   whole segments, so a batch that fits into free places of the arena raises the peak by less than it prepares.
// - The time: seven batches, the replaces one after the other to the changed state and back, the members added and the commit
//   apart.
// - A batch that the memory limit refuses is a line that says so, and the run goes on.
// Maintenance in the background is off.
internal static class MembersBatchesScenario
{
    public const string Name = "index-members-batches";

    // An odd number: after the batch whose memory is measured the last of them restores the products.
    private const int Repeats = 7;

    private const int Checked = 10;

    private static readonly (string Title, int Words, int Characteristics)[] Kinds =
    [
        ("only the price changes", 0, 0),
        ("the price, 5 of 20 words and 4 of 15 characteristics change", 5, 4),
    ];

    public static IReadOnlyList<string> Run(int products, IReadOnlyList<int> sizes)
    {
        var catalog = new ProductCatalog(products);
        var held = new HeldPersistence(holding: false, record: false);

        using var items = catalog.Load(indexed: true, new EngineTestInputs { Persistence = held, DisableBackgroundMaintenance = true });

        List<string> lines =
        [
            $"Products: {ReadSeries.Number(products)} of ProductCatalog",
            items.Loaded,
            $"The memory limit: {MembersFigures.Mebibytes(items.Database.Budget.Limit)} MiB",
        ];

        foreach (var size in sizes)
        {
            CatalogProduct[] loaded = [.. Enumerable.Range(0, size).Select(member => catalog.Products[(long)member * products / size])];

            lines.Add("");

            foreach (var (title, words, characteristics) in Kinds)
            {
                var changed = Array.ConvertAll(loaded, product => ProductCatalog.Changed(product, words, characteristics));
                var moved = ReadSeries.Number((long)size * (words + characteristics));

                Measure($"a batch of {ReadSeries.Number(size)} products, {title}", $"{moved} entries come and {moved} go", loaded, changed);
            }

            MeasureInserts($"a batch of {ReadSeries.Number(size)} new products", size);
        }

        return lines;

        void Measure(string batch, string entries, CatalogProduct[] loaded, CatalogProduct[] changed) => OrRefused(batch, () =>
        {
            var times = new List<(TimeSpan Filling, TimeSpan Committing)>();

            lines.Add($"{batch}, {entries}: {Memory(items.Database, held, changed, Replace)}");
            Check(items, catalog, changed, loaded);

            // From the changed state the batch before left, and to the loaded one with the last.
            for (var repeat = 0; repeat < Repeats; repeat++)
            {
                times.Add(Time(items.Database, repeat % 2 == 0 ? loaded : changed, Replace));
            }

            lines.Add($"{batch}: {Times(times, loaded.Length)}");
            Check(items, catalog, loaded, changed);
        });

        void MeasureInserts(string batch, int size) => OrRefused(batch, () =>
        {
            var added = ProductCatalog.ProductsFrom(products, size);
            var times = new List<(TimeSpan Filling, TimeSpan Committing)>();

            lines.Add($"{batch}, {ReadSeries.Number((long)size * ProductCatalog.EntriesOfOne)} entries come: {Memory(items.Database, held, added, Insert)}");
            CheckStates(items, added, added);
            DeleteAgain(added);

            for (var repeat = 0; repeat < Repeats; repeat++)
            {
                times.Add(Time(items.Database, added, Insert));
                DeleteAgain(added);
            }

            lines.Add($"{batch}: {Times(times, size)}");
        });

        void DeleteAgain(CatalogProduct[] added)
        {
            _ = Time(items.Database, added, Delete);
            catalog.CheckEntries(items.Database, indexed: true);
        }

        void OrRefused(string batch, Action measure)
        {
            try
            {
                measure();
            }
            catch (LatticeException refusal) when (refusal.Error == LatticeErrorEnum.WriteRejected)
            {
                lines.Add($"{batch}: refused, limit {refusal.Limit}, under a memory limit of {MembersFigures.Mebibytes(items.Database.Budget.Limit)} MiB: {refusal.Message}");
            }
        }
    }

    private static void Insert(ILatticeWriteBatch batch, CatalogProduct product) => batch.Insert(product);

    private static void Replace(ILatticeWriteBatch batch, CatalogProduct product) => batch.Replace(product);

    private static void Delete(ILatticeWriteBatch batch, CatalogProduct product) => batch.Delete(product);

    private static string Memory(EngineDatabase database, HeldPersistence held, CatalogProduct[] states, Action<ILatticeWriteBatch, CatalogProduct> add)
    {
        EngineSide.SettleAsync(database, CancellationToken.None).GetAwaiter().GetResult();

        var rest = database.Budget.Charged;
        var preparedAtRest = database.Counters.Arena.PreparedBytes;

        database.ResetBudgetPeak();
        held.Hold();

        try
        {
            using var batch = Filled(database, states, add);
            var commit = batch.CommitAsync().AsTask();

            // A refused commit has completed, or completes after the engine has freed what it can.
            if (!SpinWait.SpinUntil(() => commit.IsCompleted || held.Held == 1, TimeSpan.FromMinutes(1)))
            {
                throw new InvalidOperationException("The commit of the batch was neither held nor completed within a minute.");
            }

            var prepared = database.Counters.Arena.PreparedBytes - preparedAtRest;

            held.ReleaseAll();
            commit.GetAwaiter().GetResult();

            var peak = database.Budget.Peak - rest;

            return $"the budget is charged {MembersFigures.Mebibytes(peak)} MiB above the rest at its peak, {IndexSearchScenario.PerOne(peak, states.Length)} bytes a product; {MembersFigures.Mebibytes(prepared)} MiB of prepared blocks while its commit is held, {IndexSearchScenario.PerOne(prepared, states.Length)} bytes a product; the rest {MembersFigures.Mebibytes(rest)} MiB";
        }
        finally
        {
            held.ReleaseAll();
        }
    }

    private static (TimeSpan Filling, TimeSpan Committing) Time(EngineDatabase database, CatalogProduct[] states, Action<ILatticeWriteBatch, CatalogProduct> add)
    {
        database.DrainRetired();

        var started = Stopwatch.GetTimestamp();

        using var batch = Filled(database, states, add);

        var filling = Stopwatch.GetElapsedTime(started);

        started = Stopwatch.GetTimestamp();
        IndexedItems.Wait(batch.CommitAsync());

        return (filling, Stopwatch.GetElapsedTime(started));
    }

    private static string Times(List<(TimeSpan Filling, TimeSpan Committing)> batches, int size)
    {
        var median = batches.Select(batch => batch.Committing).Order().ElementAt(batches.Count / 2);

        return $"its commit {MembersFigures.Spread(batches.Select(batch => batch.Committing))}, the median {(median.TotalMicroseconds / size).ToString("F2", CultureInfo.InvariantCulture)} µs a product; its members added before, {MembersFigures.Spread(batches.Select(batch => batch.Filling))}";
    }

    private static ILatticeWriteBatch Filled(EngineDatabase database, CatalogProduct[] states, Action<ILatticeWriteBatch, CatalogProduct> add)
    {
        var batch = database.CreateWriteBatch();

        try
        {
            foreach (var state in states)
            {
                add(batch, state);
            }

            return batch;
        }
        catch
        {
            batch.Dispose();
            throw;
        }
    }

    private static void Check(LoadedItems<CatalogProduct> items, ProductCatalog catalog, CatalogProduct[] now, CatalogProduct[] before)
    {
        catalog.CheckEntries(items.Database, indexed: true);
        CheckStates(items, now, before);
    }

    private static void CheckStates(LoadedItems<CatalogProduct> items, CatalogProduct[] now, CatalogProduct[] before)
    {
        for (var member = 0; member < Math.Min(Checked, now.Length); member++)
        {
            ProductCatalog.CheckState(items, now[member], before[member], indexed: true);
        }
    }
}
