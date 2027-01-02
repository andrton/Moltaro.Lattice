using System.Diagnostics;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Children;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Persistence;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes.Members;

// What the three indexes over members of a ProductCatalog cost a load, against the same products without them:
// - the inserts of one caller into a Durable master whose store is memory (BaseStore): the first tenth of the products one
//   by one, each awaited before the next, and the others in batches of 100;
// - the open of a master from the base that this master saved, and the load of a child from the master just opened, in the
//   same process. Both build the indexes from the products. Each is timed from OpenAsync to Ready.
// A line of an open gives what the budget of the instance is charged once it is Ready, its peak since the open began, which
// holds the memory the build sorts in, and the bytes of the arena in its live blocks. The live bytes beyond the instance of
// the same kind without the indexes, in the same round, are what an index entry takes. The last lines give each index on its
// own: the bytes of its nodes for an entry, after the inserts and after a build.
//
// The opens run in three rounds, the order of the two forms rotated.
internal static class MembersLoadScenario
{
    public const string Name = "index-members-load";

    private const int Rounds = 3;

    // One product in so many is inserted alone, the others in batches of BatchSize.
    private const int OneIn = 10;

    private const int BatchSize = 100;

    private static readonly bool[] Forms = [true, false];

    public static IReadOnlyList<string> Run(int products)
    {
        var catalog = new ProductCatalog(products);
        var stores = new Dictionary<bool, BaseStore>();
        var entries = (long)products * ProductCatalog.EntriesOfOne;
        var ofEachIndex = new List<string>();

        List<string> lines =
        [
            $"Products: {ReadSeries.Number(products)} of ProductCatalog, {ReadSeries.Number(entries)} entries in the three indexes",
        ];

        foreach (var indexed in Forms)
        {
            stores.Add(indexed, new BaseStore());

            using var master = Master(stores[indexed], indexed);

            master.OpenAsync().AsTask().GetAwaiter().GetResult();
            lines.AddRange(Insert(master, catalog, indexed));

            if (indexed)
            {
                ofEachIndex.AddRange(Nodes(master, "after the inserts"));
            }
        }

        for (var round = 0; round < Rounds; round++)
        {
            var opens = new List<Opened>();

            for (var position = 0; position < Forms.Length; position++)
            {
                var indexed = Forms[(position + round) % Forms.Length];

                using var master = Master(stores[indexed], indexed);

                opens.Add(Open(master, "a master", indexed, catalog));

                using var child = (EngineDatabase)LatticeDatabase.Create(ChildLoadScenario.ChildOptions(master.ListenUri!));

                opens.Add(Open(child, "a child", indexed, catalog));

                if (indexed && round == Rounds - 1)
                {
                    ofEachIndex.AddRange(Nodes(master, "after the build of a master"));
                }
            }

            lines.Add("");
            lines.AddRange(opens.Select(opened => $"round {round + 1}, {opened.Line(products, opened.Indexed ? opens.Single(other => !other.Indexed && other.Kind == opened.Kind) : null, entries)}"));
        }

        return [.. lines, "", .. ofEachIndex];
    }

    // A Durable master over the store, whose close saves the whole base.
    private static EngineDatabase Master(BaseStore store, bool indexed) =>
        (EngineDatabase)LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = store,
            Schema = ProductCatalog.Schema(indexed),
            ListenUri = new Uri("lattice://127.0.0.1:0"),
            CheckpointJournalBytes = long.MaxValue,
            CheckpointAge = TimeSpan.FromDays(1),
        });

    private static List<string> Insert(EngineDatabase master, ProductCatalog catalog, bool indexed)
    {
        var products = master.Set<CatalogProduct>();
        var alone = catalog.Products[..(catalog.Products.Length / OneIn)];
        var together = catalog.Products[alone.Length..];
        var ofAlone = new List<TimeSpan>(alone.Length);

        foreach (var product in alone)
        {
            var insertStarted = Stopwatch.GetTimestamp();

            products.InsertAsync(product).AsTask().GetAwaiter().GetResult();
            ofAlone.Add(Stopwatch.GetElapsedTime(insertStarted));
        }

        var started = Stopwatch.GetTimestamp();

        foreach (var members in together.Chunk(BatchSize))
        {
            using var batch = master.CreateWriteBatch();

            foreach (var product in members)
            {
                batch.Insert(product);
            }

            batch.CommitAsync().AsTask().GetAwaiter().GetResult();
        }

        var ofTogether = Stopwatch.GetElapsedTime(started);

        catalog.CheckEntries(master, indexed);
        master.DrainRetired();

        return
        [
            $"the first {ReadSeries.Number(alone.Length)} products inserted one by one, {MembersFigures.Form(indexed)}: {Inserted(TimeSpan.FromTicks(ofAlone.Sum(one => one.Ticks)), alone.Length)}; one insert {MembersFigures.Spread(ofAlone)}",
            $"the other {ReadSeries.Number(together.Length)} products inserted in batches of {BatchSize}, {MembersFigures.Form(indexed)}: {Inserted(ofTogether, together.Length)}; {MembersFigures.Mebibytes(master.Counters.Arena.LiveBytes)} MiB live in the arena afterwards",
        ];
    }

    private static string Inserted(TimeSpan elapsed, int products) =>
        $"{MembersFigures.Milliseconds(elapsed)} ms, {StepWindow.PerSecond(products / elapsed.TotalSeconds)} inserts/s";

    private static Opened Open(EngineDatabase database, string kind, bool indexed, ProductCatalog catalog)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();

        database.OpenAsync().AsTask().GetAwaiter().GetResult();

        var time = Stopwatch.GetElapsedTime(started);

        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;

        var (charged, peak) = (database.Budget.Charged, database.Budget.Peak);
        var live = database.Counters.Arena.LiveBytes;
        var loaded = database.Set<CatalogProduct>().Enumerate().Count();

        if (loaded != catalog.Products.Length)
        {
            throw new InvalidOperationException($"The open of {kind} loaded {loaded} products of {catalog.Products.Length}.");
        }

        catalog.CheckEntries(database, indexed);

        return new Opened(kind, indexed, time, charged, peak, live, allocated);
    }

    // The nodes of each of the three indexes, read under the lock of the writes.
    private static List<string> Nodes(EngineDatabase database, string when)
    {
        var lines = new List<string>();

        while (!database.TryRunMaintenanceStep(parts =>
        {
            foreach (var index in parts.Tables.InSchemaOrder[0].MemberIndexes)
            {
                var nodes = index.Tree.Nodes().Count;
                var bytes = (long)nodes * index.Layout.NodeBytes;

                lines.Add($"{index.Definition.Name}, {when}: {ReadSeries.Number(index.Entries)} entries in {ReadSeries.Number(nodes)} nodes of {ReadSeries.Number(index.Layout.NodeBytes)} bytes; {IndexSearchScenario.PerOne(bytes, index.Entries)} bytes of its nodes an entry");
            }
        }))
        {
            Thread.Yield();
        }

        return lines;
    }

    private sealed record Opened(string Kind, bool Indexed, TimeSpan Time, long Charged, long Peak, long Live, long Allocated)
    {
        public string Line(int products, Opened? without, long entries)
        {
            var line = $"the open of {Kind}, {MembersFigures.Form(Indexed)}: Ready in {MembersFigures.Milliseconds(Time)} ms; the budget is charged {MembersFigures.Mebibytes(Charged)} MiB once Ready and {MembersFigures.Mebibytes(Peak)} MiB at the peak of the open; {MembersFigures.Mebibytes(Live)} MiB live in the arena, {IndexSearchScenario.PerOne(Live, products)} bytes a product; {MembersFigures.Mebibytes(Allocated)} managed MiB allocated by the process";

            return without is null ? line : $"{line}; {IndexSearchScenario.PerOne(Live - without.Live, entries)} live bytes an index entry";
        }
    }
}
