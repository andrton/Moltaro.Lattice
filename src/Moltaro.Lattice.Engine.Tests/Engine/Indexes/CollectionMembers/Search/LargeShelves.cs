using System.Diagnostics;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search;

// A database with a few shelves of very many members, whose reads have a time limit by a clock that a test moves. Made once for
// the tests that only search it.
public sealed class LargeShelves : IAsyncLifetime
{
    public const int Shelves = 6;

    // The members of every shelf: 1 to this.
    public const int Members = 20_000;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    private readonly EngineDatabase _database;

    // In ticks of Stopwatch.
    private long _now;

    public LargeShelves() => _database = EngineDatabase.Create(
        new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = ShelfAccess.Of("Int64").Compile("Utf8"),
            ReadTimeLimit = Limit,
        },
        new EngineTestInputs { ReadTimestamps = () => Volatile.Read(ref _now) });

    internal EngineDatabase Database => _database;

    // Each read that is under way has spent more than its time.
    public void PassTheTimeLimit() => Interlocked.Add(ref _now, 2 * (long)Limit.TotalSeconds * Stopwatch.Frequency);

    public async ValueTask InitializeAsync()
    {
        await _database.OpenAsync();

        for (var id = 1; id <= Shelves; id++)
        {
            await _database.Set<Shelf<long, long?>>().InsertAsync(
                new Shelf<long, long?> { Id = id, Row = 1, Elements = [id], Members = [.. Enumerable.Range(1, Members)] });
        }
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();
}
