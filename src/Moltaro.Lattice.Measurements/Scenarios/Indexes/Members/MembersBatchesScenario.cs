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
// characteristics of each.
// - The memory: what the budget of the instance is charged above the rest at the peak of the batch, from its first member to
//   its publication; and the prepared blocks of the arena while its commit is held (HeldPersistence), its new roots and the
//   nodes reserved for its indexes. The database is brought to rest before the batch. The budget is charged for the arena by
//   whole segments, so a batch that fits into free places of the arena raises the peak by less than it prepares.
// - The time: seven batches, one after the other to the changed state and back, the members added and the commit apart.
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
                var batch = $"a batch of {ReadSeries.Number(size)} products, {title}";

                try
                {
                    lines.Add($"{batch}, {moved} entries come and {moved} go: {Memory(items.Database, held, changed)}");
                    Check(items, catalog, changed, loaded);
                    lines.Add($"{batch}: {Times(items.Database, loaded, changed)}");
                    Check(items, catalog, loaded, changed);
                }
                catch (LatticeException refusal) when (refusal.Error == LatticeErrorEnum.WriteRejected)
                {
                    lines.Add($"{batch}: refused, limit {refusal.Limit}, under a memory limit of {MembersFigures.Mebibytes(items.Database.Budget.Limit)} MiB: {refusal.Message}");
                }
            }
        }

        return lines;
    }

    private static string Memory(EngineDatabase database, HeldPersistence held, CatalogProduct[] states)
    {
        EngineSide.SettleAsync(database, CancellationToken.None).GetAwaiter().GetResult();

        var rest = database.Budget.Charged;
        var preparedAtRest = database.Counters.Arena.PreparedBytes;

        database.ResetBudgetPeak();
        held.Hold();

        try
        {
            using var batch = Filled(database, states);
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

    // The products have the changed state before the first batch and the loaded one after the last.
    private static string Times(EngineDatabase database, CatalogProduct[] loaded, CatalogProduct[] changed)
    {
        var filling = new List<TimeSpan>();
        var committing = new List<TimeSpan>();

        for (var repeat = 0; repeat < Repeats; repeat++)
        {
            database.DrainRetired();

            var started = Stopwatch.GetTimestamp();

            using var batch = Filled(database, repeat % 2 == 0 ? loaded : changed);

            filling.Add(Stopwatch.GetElapsedTime(started));
            started = Stopwatch.GetTimestamp();
            IndexedItems.Wait(batch.CommitAsync());
            committing.Add(Stopwatch.GetElapsedTime(started));
        }

        var median = committing.Order().ElementAt(Repeats / 2);

        return $"its commit {MembersFigures.Spread(committing)}, the median {(median.TotalMicroseconds / loaded.Length).ToString("F2", CultureInfo.InvariantCulture)} µs a product; its members added before, {MembersFigures.Spread(filling)}";
    }

    private static ILatticeWriteBatch Filled(EngineDatabase database, CatalogProduct[] states)
    {
        var batch = database.CreateWriteBatch();

        try
        {
            foreach (var state in states)
            {
                batch.Replace(state);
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

        for (var member = 0; member < Math.Min(Checked, now.Length); member++)
        {
            ProductCatalog.CheckState(items, now[member], before[member], indexed: true);
        }
    }
}
