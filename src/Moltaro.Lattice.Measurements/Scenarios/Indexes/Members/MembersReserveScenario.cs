using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Data;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Indexes.Members;

// What a master keeps so that one delete always fits (Engine.Entities.DeleteDemand): bytes of the budget, and blocks of the
// arena for the nodes of the indexes. It is read
// - of an empty database without the three indexes of a ProductCatalog and of one with them;
// - with the products of the catalog, brought to rest;
// - after one product more was inserted, with 1,000 words and then with 20,000, and deleted again. The lines give the charge of
//   the budget after the delete, what compaction gives back of it, and what stays above the catalog as it was.
// A charge is given with the segments of the arena in it and what lies in them: live blocks with the slack of their slots,
// the blocks held for a delete, and the rest, which is free or reserved for the next write.
// Compaction is run by the scenario until it finds no work (EngineSide.SettleAsync); maintenance in the background is off.
internal static class MembersReserveScenario
{
    public const string Name = "index-members-reserve";

    private static readonly int[] Words = [1_000, 20_000];

    public static IReadOnlyList<string> Run(int products)
    {
        var catalog = new ProductCatalog(products);
        List<string> lines = [$"Products: {ReadSeries.Number(products)} of ProductCatalog"];

        foreach (var indexed in new[] { false, true })
        {
            using var empty = EngineDatabase.Create(
                new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceMode = LatticePersistenceModeEnum.MemoryOnly, Schema = ProductCatalog.Schema(indexed) },
                new EngineTestInputs { DisableBackgroundMaintenance = true });

            empty.OpenAsync().AsTask().GetAwaiter().GetResult();
            lines.Add($"an empty database {MembersFigures.Form(indexed)}: {Held.In(empty).Reserve}");
        }

        using var items = catalog.Load(indexed: true, new EngineTestInputs { DisableBackgroundMaintenance = true });

        lines.Add(items.Loaded);

        var atRest = AtRest(items.Database);

        lines.Add($"with the products of the catalog: {atRest.Reserve}; {atRest.Charge}");

        foreach (var words in Words)
        {
            var large = Large(products + 1L, words);

            IndexedItems.Wait(items.ByClass.InsertAsync(large));

            if (items.ByClass.Get(large.Id)?.Words.Count != words)
            {
                throw new InvalidOperationException($"The product of {words} words was not found as it was inserted.");
            }

            IndexedItems.Wait(items.ByClass.DeleteAsync(large.Id));
            items.Database.DrainRetired();
            catalog.CheckEntries(items.Database, indexed: true);

            var deleted = Held.In(items.Database);
            var compacted = AtRest(items.Database);

            lines.Add($"after a product with {ReadSeries.Number(words)} words was inserted and deleted: {deleted.Reserve}; {deleted.Charge}");
            lines.Add($"after compaction then: {MembersFigures.Mebibytes(deleted.Charged - compacted.Charged)} MiB and {deleted.Segments - compacted.Segments} segments given back; {MembersFigures.Mebibytes(compacted.Charged - atRest.Charged)} MiB stay above the catalog as it was; {compacted.Reserve}; {compacted.Charge}");
        }

        return lines;
    }

    private static Held AtRest(EngineDatabase database)
    {
        EngineSide.SettleAsync(database, CancellationToken.None).GetAwaiter().GetResult();

        return Held.In(database);
    }

    // A product with so many different words, taken evenly from the vocabulary, and without barcodes and characteristics.
    private static CatalogProduct Large(long id, int words) => new()
    {
        Id = id,
        Name = "A product of many words",
        Words = [.. Enumerable.Range(0, words).Select(word => ProductCatalog.Vocabulary[word * (ProductCatalog.Vocabulary.Count / words)])],
    };

    private sealed record Held(long ReserveBytes, long BlockBytes, long UsedBytes, long Charged, int Segments, long SegmentBytes)
    {
        public string Charge => $"the budget is charged {MembersFigures.Mebibytes(Charged)} MiB, {MembersFigures.Mebibytes(SegmentBytes)} of them in {Segments} segments, where {MembersFigures.Mebibytes(UsedBytes)} are live, {MembersFigures.Mebibytes(BlockBytes)} held for a delete and {MembersFigures.Mebibytes(SegmentBytes - UsedBytes - BlockBytes)} the rest";

        public string Reserve => $"the reserve for a delete is {ReadSeries.Number(ReserveBytes)} bytes of the budget and {ReadSeries.Number(BlockBytes)} bytes of blocks for nodes";

        public static Held In(EngineDatabase database)
        {
            var arena = database.Counters.Arena;

            return new Held(database.Budget.DeleteReserve, arena.HeldBytes, arena.LiveBytes + arena.ClassSlackBytes, database.Budget.Charged, arena.Segments, (long)arena.Segments * new ArenaOptions().SegmentSize);
        }
    }
}
