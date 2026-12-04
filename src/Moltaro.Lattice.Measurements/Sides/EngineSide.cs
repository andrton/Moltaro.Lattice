using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Workload;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Sides;

// The engine as a side of the memory comparison: one MemoryOnly master that holds the reference fixture.
// A read goes through the set of its entity type by name, a search through the named index, a view
// through TryView; a step of the churn trace is one write.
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

    public ValueTask ApplyAsync(ChurnStep step, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The engine side is not built yet.");

    public ValueTask WriteAsync(WriteCall call, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The engine side is not built yet.");

    public IEnumerable<LatticeRecord> Records() =>
        throw new NotSupportedException("The engine side is not built yet.");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
