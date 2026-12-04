using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Workload;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Sides;

// The engine as a side of the memory comparison: one MemoryOnly master that holds the reference fixture.
// A read goes through the set of its entity type by name, a search through the named index, a view
// through TryView; a write through the set by name, a batch through a write batch.
internal sealed class EngineSide : IFixtureSide, IAsyncDisposable
{
    public string Name => "engine";

    // The database of this side.
    public EngineDatabase Database => throw new NotSupportedException("The engine side is not built yet.");

    // Opens a MemoryOnly master of the schema with the inputs given, inserts the records into it one by
    // one, and returns it when every insert completed.
    public static Task<EngineSide> LoadAsync(LatticeSchema schema, IEnumerable<LatticeRecord> fixture, EngineTestInputs inputs,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("The engine side is not built yet.");

    public ReadAnswer Read(ReadRequest request) =>
        throw new NotSupportedException("The engine side is not built yet.");

    public ValueTask WriteAsync(IReadOnlyList<RootChange> changes, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The engine side is not built yet.");

    public IEnumerable<LatticeRecord> Records() =>
        throw new NotSupportedException("The engine side is not built yet.");

    // Brings the engine to rest before its footprint is read, with no write of the caller in flight: what
    // writes retired is drained, and maintenance runs until a whole sweep of it reports no work. It
    // completes when nothing is retired, prepared or queued.
    public Task SettleAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("The engine side is not built yet.");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
