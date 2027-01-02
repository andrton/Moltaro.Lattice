using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Engine.Maintenance;
using Moltaro.Lattice.Measurements.Workload;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Sides;

// The engine as a side of the memory comparison: one MemoryOnly master that holds the reference fixture.
// A read goes through the set of its entity type by name, a search through the named index, a view
// through TryView; a write through the set by name, a batch through a write batch. Any number of threads
// may read and write through it at once, as through the database.
internal sealed class EngineSide : IFixtureSide, IAsyncDisposable
{
    private readonly Dictionary<string, ILatticeSet> _sets;

    private readonly Dictionary<(string EntityType, string Index), ILatticeIndex<LatticeRecord>> _indexes;

    private EngineSide(EngineDatabase database, LatticeSchema schema)
    {
        Database = database;
        _sets = schema.EntityTypes.ToDictionary(entityType => entityType.Name, entityType => database.Set(entityType.Name), StringComparer.Ordinal);
        _indexes = schema.EntityTypes
            .SelectMany(entityType => entityType.Indexes.Select(index => (entityType.Name, index.Name)))
            .ToDictionary(pair => pair, pair => _sets[pair.Item1].Index(pair.Item2));
    }

    // The name of the engine side in a command line and in a report.
    public const string SideName = "engine";

    public string Name => SideName;

    // The database of this side.
    public EngineDatabase Database { get; }

    // Opens a MemoryOnly master of the schema with the inputs given, inserts the records into it one by
    // one, and returns it when every insert completed.
    public static async Task<EngineSide> LoadAsync(LatticeSchema schema, IEnumerable<LatticeRecord> fixture, EngineTestInputs inputs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(inputs);

        var database = EngineDatabase.Create(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, Schema = schema, PersistenceMode = LatticePersistenceModeEnum.MemoryOnly }, inputs);

        try
        {
            await database.OpenAsync(cancellationToken);

            var side = new EngineSide(database, schema);

            foreach (var record in fixture)
            {
                await side._sets[record.EntityType.Name].InsertAsync(record, cancellationToken);
            }

            return side;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public ReadAnswer Read(ReadRequest request) =>
        request.Class == ReadClassEnum.View ? ReadAnswer.OfView(View(request)) : ReadAnswer.Of(Find(request));

    // Makes the read given as an application would and returns how many entities it found, for a timed
    // read whose answer is not compared.
    public int Run(ReadRequest request) =>
        request.Class == ReadClassEnum.View ? (View(request) is null ? 0 : 1) : Find(request).Count;

    public async ValueTask WriteAsync(IReadOnlyList<RootChange> changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);

        if (changes.Count == 1)
        {
            await WriteOneAsync(changes[0], cancellationToken);

            return;
        }

        var batch = Database.CreateWriteBatch();

        foreach (var change in changes)
        {
            var set = _sets[change.EntityType];

            switch (change.Kind)
            {
                case RootChangeKindEnum.Assign:
                    batch.Update(Update(set, change));
                    break;
                case RootChangeKindEnum.Save:
                    batch.Replace(change.Record!);
                    break;
                case RootChangeKindEnum.Insert:
                    batch.Insert(change.Record!);
                    break;
                default:
                    Delete(batch, change);
                    break;
            }
        }

        await batch.CommitAsync(cancellationToken);
    }

    public IEnumerable<LatticeRecord> Records()
    {
        foreach (var set in _sets.Values.OrderBy(set => set.EntityType.Id))
        {
            var key = set.EntityType.PrimaryKey[0].Name;
            var records = set.Enumerate().ToList();

            records.Sort((left, right) => CompareKeys(left[key], right[key]));

            foreach (var record in records)
            {
                yield return record;
            }
        }
    }

    // Brings the engine to rest before its footprint is read, with no write of the caller in flight: what
    // writes retired is drained, and maintenance runs until a whole sweep of it reports no work. It
    // completes when nothing is retired or queued. A sweep is run by a maintenance of its own, which starts
    // at the first region of the arena, so that a sweep is known to have covered every region; it takes
    // the turns of the instance's own maintenance under the same lock, between two writes.
    public Task SettleAsync(CancellationToken cancellationToken) => SettleAsync(Database, cancellationToken);

    // The same for a database that is no side.
    public static async Task SettleAsync(EngineDatabase database, CancellationToken cancellationToken)
    {
        database.DrainRetired();

        while (true)
        {
            var sweep = new AutomaticMaintenance();
            var worked = false;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                MaintenanceTurnSample sample = default;

                if (!database.TryRunMaintenanceStep(parts => sample = sweep.Step(parts)))
                {
                    await Task.Yield();
                    continue;
                }

                worked |= sample.ReclamationWork != 0 || !sample.Source.IsNull || sample.SegmentsReturned != 0;

                // A turn that selects less than its limit and finds no source has reached the end of the
                // regions its sweep took at its start.
                if (sample.Source.IsNull && sample.SelectionWork < AutomaticMaintenance.SelectionWorkLimit)
                {
                    break;
                }
            }

            database.DrainRetired();

            if (!worked)
            {
                return;
            }
        }
    }

    public ValueTask DisposeAsync() => Database.DisposeAsync();

    private List<LatticeRecord> Find(ReadRequest request)
    {
        var set = _sets[request.EntityType];

        switch (request.Class)
        {
            case ReadClassEnum.Identifier:
                var record = request.Identifier is string text ? set.Get(text) : set.Get((long)request.Identifier!);

                return record is null ? [] : [record];
            case ReadClassEnum.ExactIndex:
                var exact = request.Second is null ? IndexKey.Equal(request.First!) : IndexKey.Equal(request.First!, request.Second);

                return [.. _indexes[(request.EntityType, request.Index!)].Find(exact)];
            case ReadClassEnum.Range:
                var from = request.From is null ? (IndexBound?)null : IndexBound.Inclusive(request.From);
                var leading = request.First is null ? IndexKey.All : IndexKey.Equal(request.First);
                var range = from is null ? leading : leading.Range(from, null);

                return [.. _indexes[(request.EntityType, request.Index!)].Find(range).Take(ReadMix.RangeLimit)];
            default:
                throw new ArgumentException($"A {request.Class} read returns no records.", nameof(request));
        }
    }

    // The values a view of a user reads, or null when no user has the key.
    private string? View(ReadRequest request) =>
        _sets[request.EntityType].TryView((long)request.Identifier!, static view =>
            ReadAnswer.ViewContent(view["Login"].GetString(), view["Region"].GetString(), view["Groups"].List[0].Get<long>()), out var content)
            ? content
            : null;

    private Task WriteOneAsync(RootChange change, CancellationToken cancellationToken)
    {
        var set = _sets[change.EntityType];

        return change.Kind switch
        {
            RootChangeKindEnum.Assign => Update(set, change).CommitAsync(cancellationToken).AsTask(),
            RootChangeKindEnum.Save => set.ReplaceAsync(change.Record!, cancellationToken).AsTask(),
            RootChangeKindEnum.Insert => set.InsertAsync(change.Record!, cancellationToken).AsTask(),
            _ => change.Key is string text ? set.DeleteAsync(text, cancellationToken).AsTask() : set.DeleteAsync((long)change.Key, cancellationToken).AsTask(),
        };
    }

    // A partial update of the root of the change that assigns its value to its field.
    private static LatticeUpdate Update(ILatticeSet set, RootChange change)
    {
        var update = change.Key is string text ? set.CreateUpdate(text) : set.CreateUpdate((long)change.Key);

        _ = change.Value switch
        {
            string value => update.Assign(change.Field!, value),
            bool value => update.Assign(change.Field!, value),
            long value => update.Assign(change.Field!, value),
            var other => throw new ArgumentException($"The traces assign no value of the type of {other}.", nameof(change)),
        };

        return update;
    }

    private static void Delete(ILatticeWriteBatch batch, RootChange change)
    {
        if (change.Key is string text)
        {
            batch.Delete(change.EntityType, text);
        }
        else
        {
            batch.Delete(change.EntityType, (long)change.Key);
        }
    }

    // Keys of one entity type are all Int64 or all String, a String compared ordinally.
    private static int CompareKeys(object? left, object? right) => (left, right) switch
    {
        (long a, long b) => a.CompareTo(b),
        (string a, string b) => string.CompareOrdinal(a, b),
        _ => throw new ArgumentException("The keys of one entity type are of one type."),
    };
}
