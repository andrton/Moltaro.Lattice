using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// A MemoryOnly database of the one entity type of a schema, with the items given inserted through their class, one after
// the other on this thread, and the inputs of the engine given (exception X3) or none.
internal sealed class LoadedItems<TEntity> : IDisposable
    where TEntity : class
{
    public LoadedItems(LatticeSchema schema, IReadOnlyCollection<TEntity> items, EngineTestInputs? inputs = null)
    {
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
        };

        Database = inputs is null ? (EngineDatabase)LatticeDatabase.Create(options) : EngineDatabase.Create(options, inputs);
        Database.OpenAsync().AsTask().GetAwaiter().GetResult();

        ByClass = Database.Set<TEntity>();
        ByName = Database.Set(ByClass.EntityType.Name);

        var inserting = Stopwatch.StartNew();

        foreach (var item in items)
        {
            ByClass.InsertAsync(item).AsTask().GetAwaiter().GetResult();
        }

        Loaded = $"Database: the engine, MemoryOnly, {ByClass.EntityType.Indexes.Count} secondary {(ByClass.EntityType.Indexes.Count == 1 ? "index" : "indexes")}; {ReadSeries.Number(items.Count)} items inserted through the class in {ReadSeries.Seconds(inserting.Elapsed)} s";
    }

    public EngineDatabase Database { get; }

    public ILatticeSet<TEntity> ByClass { get; }

    public ILatticeSet ByName { get; }

    // The line of a report that says what was loaded, and how long it took.
    public string Loaded { get; }

    public void Dispose() => Database.Dispose();
}
