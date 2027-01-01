using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.Measurements.Scenarios.Writes;
using Moltaro.Lattice.PostgreSql;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Persistence;

// The scenarios durable-sizes-commits and durable-sizes-saves: the time, the processor time and the bytes allocated of
// one durable commit, of 1 KiB and of 8 MiB, and of one save of the base, of 1 root and of 4,096. Each series has a
// Durable master of its own on the PostgreSQL of LATTICE_MEASURE_POSTGRES, which saves the base only where a series
// asks for it, and one caller. The name before the colon of a line stays the same from build to build.
internal static class DurableSizesScenario
{
    public const string CommitsName = "durable-sizes-commits";

    public const string SavesName = "durable-sizes-saves";

    private const int SmallBytes = 1024;

    private const int LargeBytes = 8 * 1024 * 1024;

    private const ulong DataSeed = 34;

    private const string Described =
        "Series: 1 caller, each commit or save awaited before the next; the processor time and the bytes are those of the whole process";

    public static async Task<IReadOnlyList<string>> RunCommitsAsync()
    {
        var connectionString = DurableWriteScenario.ConnectionString(CommitsName);

        return
        [
            Described,
            await CommitsAsync(connectionString, "Commit of 1 KiB", entities: 1_024, SmallBytes, warmUp: 2_000, timed: 20_000),
            await CommitsAsync(connectionString, "Commit of 8 MiB", entities: 4, LargeBytes, warmUp: 10, timed: 300),
        ];
    }

    public static async Task<IReadOnlyList<string>> RunSavesAsync()
    {
        var connectionString = DurableWriteScenario.ConnectionString(SavesName);

        return
        [
            Described,
            await SavesAsync(connectionString, "Save of 1 root of 1 KiB", roots: 1, warmUp: 500, timed: 2_000),
            await SavesAsync(connectionString, "Save of 4,096 roots of 1 KiB", roots: 4_096, warmUp: 10, timed: 100),
        ];
    }

    // Each commit replaces one of the entities, in turn, so that the database does not grow.
    private static Task<string> CommitsAsync(string connectionString, string title, int entities, int bytes, int warmUp, int timed) =>
        WithMasterAsync(connectionString, entities, bytes, async (master, records) =>
        {
            var blobs = master.Set("Blob");
            var figures = await SeriesAsync(warmUp, timed, prepare: null, index => blobs.ReplaceAsync(records[index % entities]).AsTask());

            return $"{title}: {figures}";
        });

    // Before each save one commit, which is not in the figures, replaces every root. A save is one checkpoint: the calls
    // that save the roots and the one that moves the position of the base.
    private static Task<string> SavesAsync(string connectionString, string title, int roots, int warmUp, int timed) =>
        WithMasterAsync(connectionString, roots, SmallBytes, async (master, records) =>
        {
            var saves = (await master.CheckpointAsync()).Saves;
            var figures = await SeriesAsync(warmUp, timed,
                _ => CommitAsync(master, records, (batch, record) => batch.Replace(record)),
                async _ =>
                {
                    var saved = await master.CheckpointAsync();

                    if (saved.Roots != roots || saved.Saves != saves)
                    {
                        throw new InvalidOperationException($"{title}: {saved.Roots} roots in {saved.Saves} saves, not {roots} in {saves}.");
                    }
                });

            return $"{title}: {figures}, {saves + 1} calls to the store each";
        });

    private static async Task<string> WithMasterAsync(string connectionString, int entities, int bytes,
        Func<EngineDatabase, LatticeRecord[], Task<string>> series)
    {
        var store = $"lattice_sizes_{Guid.NewGuid():N}";

        try
        {
            await using var master = (EngineDatabase)await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceProvider = new LatticePostgreSqlProvider(connectionString, store),
                Schema = LargeWritesScenario.Schema,

                // No checkpoint of the master's own falls into a series.
                CheckpointAge = TimeSpan.FromDays(1),
                CheckpointJournalBytes = long.MaxValue,
            });

            var records = Records(master.Set("Blob"), entities, bytes);
            await CommitAsync(master, records, (batch, record) => batch.Insert(record));

            return await series(master, records);
        }
        finally
        {
            await DurableWriteScenario.DropAsync(connectionString, store);
        }
    }

    // Values that do not compress, so that the store writes as many bytes as a value has.
    private static LatticeRecord[] Records(ILatticeSet blobs, int count, int bytes)
    {
        var random = new FixtureRandom(DataSeed);
        var records = new LatticeRecord[count];

        for (var index = 0; index < count; index++)
        {
            var data = new byte[bytes];

            for (var place = 0; place < bytes; place += sizeof(ulong))
            {
                BitConverter.TryWriteBytes(data.AsSpan(place), random.Next());
            }

            records[index] = new LatticeRecord(blobs.EntityType) { ["Id"] = (long)index, ["Data"] = data };
        }

        return records;
    }

    private static async Task CommitAsync(EngineDatabase master, LatticeRecord[] records, Action<ILatticeWriteBatch, LatticeRecord> add)
    {
        using var batch = master.CreateWriteBatch();

        foreach (var record in records)
        {
            add(batch, record);
        }

        await batch.CommitAsync();
    }

    // Times each measured call alone. What prepare does before a call is in no figure.
    private static async Task<string> SeriesAsync(int warmUp, int timed, Func<int, Task>? prepare, Func<int, Task> measured)
    {
        for (var index = 0; index < warmUp; index++)
        {
            if (prepare is not null)
            {
                await prepare(index);
            }

            await measured(index);
        }

        var times = new long[timed];

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Each count of the bytes stops every thread, so the processor time is read on the side of it that keeps this
        // cost out of the figure.
        var preparedBytes = 0L;
        var preparedProcessor = TimeSpan.Zero;
        var bytesBefore = GC.GetTotalAllocatedBytes(precise: true);
        var processorBefore = Environment.CpuUsage.TotalTime;

        for (var index = 0; index < timed; index++)
        {
            if (prepare is not null)
            {
                var processor = Environment.CpuUsage.TotalTime;
                var bytes = GC.GetTotalAllocatedBytes(precise: true);

                await prepare(index);
                preparedBytes += GC.GetTotalAllocatedBytes(precise: true) - bytes;
                preparedProcessor += Environment.CpuUsage.TotalTime - processor;
            }

            var started = Stopwatch.GetTimestamp();

            await measured(index);
            times[index] = Stopwatch.GetTimestamp() - started;
        }

        var usedProcessor = Environment.CpuUsage.TotalTime - processorBefore - preparedProcessor;
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - bytesBefore - preparedBytes;
        Array.Sort(times);

        return $"{Percentiles(times)}, processor {Microseconds(usedProcessor / timed)} each, " +
            $"allocated {ReadSeries.Number(allocated / timed)} B each, " +
            $"{ReadSeries.Number(timed)} timed after a warm-up of {ReadSeries.Number(warmUp)}";
    }

    // A percentile is reported only when at least ten of the times lie above it.
    private static string Percentiles(long[] sorted) =>
        string.Join(", ", new[] { 50, 90, 99 }
            .Where(percentile => sorted.Length * (100 - percentile) >= 10 * 100)
            .Select(percentile => $"p{percentile} {DurableWriteScenario.Microseconds(DurableWriteScenario.Percentile(sorted, percentile / 100.0))}"));

    private static string Microseconds(TimeSpan time) =>
        $"{time.TotalMicroseconds.ToString("F1", CultureInfo.InvariantCulture)} µs";
}
