using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Allocation;
using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Node.Reports;
using Moltaro.Lattice.Measurements.Reference;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Node.Runs;

// One memory run of the gate G1, in a process of its own for the side it measures: the engine, opened
// MemoryOnly with an independent counting allocator, or one text variant of the managed reference.
// 1. The runtime is warmed: the schema is compiled, and a side of the same
//    kind is loaded with the first roots of every entity type, churned, settled, measured and dropped, so
//    that every code path of the run has been taken once.
// 2. The baseline: the heap is settled (ManagedHeap, within the manifest's bound) and its bytes taken,
//    with GC.GetTotalMemory beside.
// 3. The side is loaded from the fixture's generator, which keeps nothing: no staging of the records
//    outlives the load.
// 4. After load and after the churn trace the side settles: the engine with no write in flight drains
//    what is retired and runs maintenance until a sweep reports no work (EngineSide.SettleAsync); then the
//    heap settles. Its managed bytes beyond the baseline are taken first, then GC.GetTotalMemory, the
//    totals of the process, the components, and last the digest of every record, which has to equal the
//    fixture's digest the node computed once: a run whose side holds another state fails.
// The engine's footprint is its managed bytes and the native bytes the counting allocator granted
// (EngineFootprint); a reference's is its managed bytes, attributed by its layout count.
internal static class MemoryRun
{
    // The roots of each entity type the warm-up side holds.
    private const int WarmUpRoots = 64;

    public static async Task<MemoryReport> RunAsync(string side, string fixtureDigest, int mostCollections, CancellationToken cancellationToken)
    {
        var schema = LatticeSchema.Compile(ReferenceFixture.SchemaJson);

        await WarmUpAsync(side, schema, mostCollections, cancellationToken);

        // The allocator is the instrument, not the side: it exists before the baseline.
        var allocator = new CountingAllocator();
        var baseline = ManagedHeap.Settle(mostCollections);
        var baselineTotal = GC.GetTotalMemory(forceFullCollection: true);
        var loaded = await LoadAsync(side, schema, ReferenceFixture.Generate(schema), allocator, cancellationToken);
        var points = new List<MemoryPoint>();

        try
        {
            points.Add(await MeasureAsync(loaded, allocator, FootprintPhaseEnum.AfterLoad, baseline, baselineTotal, fixtureDigest, mostCollections, cancellationToken));

            await ChurnAsync(loaded, schema, ReferenceFixture.Generate(schema), cancellationToken);

            points.Add(await MeasureAsync(loaded, allocator, FootprintPhaseEnum.AfterChurn, baseline, baselineTotal, fixtureDigest, mostCollections, cancellationToken));
        }
        finally
        {
            if (loaded is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }

        return new MemoryReport(loaded.Name, points);
    }

    // Takes every step of the run once on the first roots of every entity type, with a counting allocator
    // and a baseline of zero of their own, and drops what it built.
    private static async Task WarmUpAsync(string side, LatticeSchema schema, int mostCollections, CancellationToken cancellationToken)
    {
        var roots = ReferenceFixture.Generate(schema)
            .GroupBy(record => record.EntityType.Name, StringComparer.Ordinal)
            .SelectMany(group => group.Take(WarmUpRoots))
            .ToList();
        var digest = ReferenceFixture.Digest(roots);
        var allocator = new CountingAllocator();
        var warm = await LoadAsync(side, schema, roots, allocator, cancellationToken);

        try
        {
            await MeasureAsync(warm, allocator, FootprintPhaseEnum.AfterLoad, 0, 0, digest, mostCollections, cancellationToken);
            await ChurnAsync(warm, schema, roots, cancellationToken);
            await MeasureAsync(warm, allocator, FootprintPhaseEnum.AfterChurn, 0, 0, digest, mostCollections, cancellationToken);
        }
        finally
        {
            if (warm is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }
    }

    private static async Task<IFixtureSide> LoadAsync(string side, LatticeSchema schema, IEnumerable<LatticeRecord> records,
        CountingAllocator allocator, CancellationToken cancellationToken) =>
        side == EngineSide.SideName
            ? await EngineSide.LoadAsync(schema, records, new EngineTestInputs { Allocator = allocator }, cancellationToken)
            : ManagedReference.Load(Enum.Parse<TextVariantEnum>(side), schema, records);

    // Applies the churn trace of the records given, one root change at a time.
    private static async Task ChurnAsync(IFixtureSide side, LatticeSchema schema, IEnumerable<LatticeRecord> records,
        CancellationToken cancellationToken)
    {
        foreach (var change in RoundTripChurn.Changes(schema, records))
        {
            await side.WriteAsync([change], cancellationToken);
        }
    }

    private static async Task<MemoryPoint> MeasureAsync(IFixtureSide side, CountingAllocator allocator, FootprintPhaseEnum phase,
        long baseline, long baselineTotal, string expectedDigest, int mostCollections, CancellationToken cancellationToken)
    {
        if (side is EngineSide engine)
        {
            await engine.SettleAsync(cancellationToken);
        }

        var managed = ManagedHeap.Settle(mostCollections) - baseline;
        var total = GC.GetTotalMemory(forceFullCollection: true) - baselineTotal;
        var totals = ProcessTotals.Read();

        var footprint = side is EngineSide settled
            ? EngineFootprint.Read(settled, allocator, phase, managed)
            : SideFootprint.Of(side.Name, phase, managed, 0, ((ManagedReference)side).Attribute());

        var digest = ReferenceFixture.Digest(side.Records());

        if (digest != expectedDigest)
        {
            throw new InvalidOperationException($"The side {side.Name} {phase} holds another state than the fixture: its digest is {digest}, the fixture's {expectedDigest}.");
        }

        return new MemoryPoint(phase, managed, footprint.NativeGrantedBytes, total, footprint.Components, totals);
    }
}
