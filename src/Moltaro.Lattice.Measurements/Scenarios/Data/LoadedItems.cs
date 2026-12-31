using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Data;

// A MemoryOnly database of the one entity type of a schema, with the items given inserted through their class, one after
// the other on this thread.
internal sealed class LoadedItems<TEntity> : IDisposable
    where TEntity : class
{
    private readonly ILatticeDatabase _database;

    public LoadedItems(LatticeSchema schema, IReadOnlyCollection<TEntity> items)
    {
        _database = LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
        });

        _database.OpenAsync().AsTask().GetAwaiter().GetResult();

        ByClass = _database.Set<TEntity>();
        ByName = _database.Set(ByClass.EntityType.Name);

        var inserting = Stopwatch.StartNew();

        foreach (var item in items)
        {
            ByClass.InsertAsync(item).AsTask().GetAwaiter().GetResult();
        }

        Loaded = $"Database: the engine, MemoryOnly, {ByClass.EntityType.Indexes.Count} secondary {(ByClass.EntityType.Indexes.Count == 1 ? "index" : "indexes")}; {ReadSeries.Number(items.Count)} items inserted through the class in {ReadSeries.Seconds(inserting.Elapsed)} s";
    }

    public ILatticeSet<TEntity> ByClass { get; }

    public ILatticeSet ByName { get; }

    // The line of a report that says what was loaded, and how long it took.
    public string Loaded { get; }

    public void Dispose() => _database.Dispose();
}
