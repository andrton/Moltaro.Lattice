using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.PostgreSql;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Options;
using Moltaro.Lattice.TestSupport.Persistence;
using Npgsql;

namespace Moltaro.Lattice.Measurements.Scenarios.Persistence;

// The scenario durable-reopen-graphs: durable-reopen on large object graphs, 100,000 roots of about 3 KiB
// each, a fiftieth of them about 30 KiB, so that some images are larger than a read buffer of the driver.
// A root is a Graph with a list of owned Nodes, each with a list and a map of strings.
//
// Three stores, each written by 8 callers in write batches of 100 graphs, each batch awaited before the next:
// - journal: no checkpoint ever runs, so every reopen replays the whole journal;
// - quiet: the triggers of the background checkpoint are off, so the close saves the whole base;
// - checkpointed: the background checkpoint runs as by default. The scenario reports how far its position
//   was behind at the end of the writes, what the close took and what the first reopen loaded. If that
//   reopen replayed a journal, one checkpoint completes the base.
// The writes of quiet and checkpointed are timed alike, so that their ratio is what the background
// checkpoint costs the writes.
//
// Then journal and checkpointed are opened again in turn, five times each, without background work, each
// timed from the call of the open to Ready, with the managed bytes allocated meanwhile, what it holds then and what it
// loaded: the managed heap of the process after a full collection, and the segments of the arena, its reserve included.
// The ratio of each pair is the time of a reopen from a complete base to that of a pure journal replay. After
// each pair the base is streamed through the provider alone, with nothing placed, and its time is given as a
// share of the reopen from the base: what the reader takes of it.
//
// The database is the one LATTICE_MEASURE_POSTGRES names; the scenario drops the schemas it creates.
internal static class DurableReopenGraphsScenario
{
    public const string Name = "durable-reopen-graphs";

    private const int Roots = 100_000;

    private const int Callers = 8;

    // The graphs of one write batch of a caller.
    private const int BatchSize = 100;

    private const int TimedReopens = 5;

    private const ulong Seed = 29;

    private static readonly LatticeSchema Schema = LatticeSchema.Compile("""
        {
          "StringEncoding": "Utf8",
          "OwnedTypes": [
            {
              "Id": 1, "Name": "Node",
              "Fields": [
                { "Id": 1, "Name": "Name", "Type": "String" },
                { "Id": 2, "Name": "Weight", "Type": "Float64" },
                { "Id": 3, "Name": "Labels", "Type": "List", "Element": { "Type": "String" } },
                { "Id": 4, "Name": "Attributes", "Type": "Map", "Key": { "Type": "String" }, "Value": { "Type": "String" } }
              ]
            }
          ],
          "EntityTypes": [
            {
              "Id": 1, "Name": "Graph",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Title", "Type": "String" },
                { "Id": 3, "Name": "Nodes", "Type": "List", "Element": { "Type": "Owned", "OwnedType": "Node" } }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByTitle", "Fields": [2] } ]
            }
          ]
        }
        """);

    public static async Task<IReadOnlyList<string>> RunAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("LATTICE_MEASURE_POSTGRES");

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException($"{Name} needs LATTICE_MEASURE_POSTGRES, a connection string to a disposable database.");
        }

        var run = Guid.NewGuid().ToString("N");
        var schemas = new[] { $"lattice_graphs_{run}_j", $"lattice_graphs_{run}_q", $"lattice_graphs_{run}_c" };
        var journal = new LatticePostgreSqlProvider(connectionString, schemas[0]);
        var quiet = new LatticePostgreSqlProvider(connectionString, schemas[1]);
        var checkpointed = new LatticePostgreSqlProvider(connectionString, schemas[2]);
        var report = new List<string> { $"Fixture: {ReadSeries.Number(Roots)} graphs of seed {Seed}" };

        try
        {
            await using (var master = await OpenAsync(journal, Schema, background: false))
            {
                report.Add($"Journal store: {await WriteAsync(master)}");
            }

            await using (var master = await OpenAsync(quiet, Schema, background: true, triggers: false))
            {
                report.Add($"Quiet store: {await WriteAsync(master)}");
                report.Add($"Quiet store: close in {ReadSeries.Seconds(await CloseAsync(master))} s");
            }

            await using (var reopened = await OpenAsync(quiet, null, background: false))
            {
                report.Add($"Quiet store, first reopen: {Loaded(reopened)}");
            }

            await using (var master = await OpenAsync(checkpointed, Schema, background: true))
            {
                report.Add($"Checkpointed store: {await WriteAsync(master)}");
                report.Add($"Checkpointed store: base position {master.CheckpointPosition} of {master.Position.Sequence} at the end of the writes");
                report.Add($"Checkpointed store: close in {ReadSeries.Seconds(await CloseAsync(master))} s");
            }

            await using (var reopened = await OpenAsync(checkpointed, null, background: false))
            {
                report.Add($"Checkpointed store, first reopen: {Loaded(reopened)}");

                if (reopened.Recovery!.Value.Entries != 0)
                {
                    var saved = await reopened.CheckpointAsync();
                    report.Add($"Checkpointed store: a checkpoint completed the base, {ReadSeries.Number(saved.Roots)} roots");
                }
            }

            var ratios = new List<double>();
            var readShares = new List<double>();

            for (var round = 1; round <= TimedReopens; round++)
            {
                var (replayTime, replayLine) = await TimedReopenAsync(journal);
                var (baseTime, baseLine) = await TimedReopenAsync(checkpointed);
                var (readTime, readLine) = await TimedReadAsync(checkpointed);
                var ratio = baseTime.TotalMilliseconds / replayTime.TotalMilliseconds;
                var readShare = readTime.TotalMilliseconds / baseTime.TotalMilliseconds;

                ratios.Add(ratio);
                readShares.Add(readShare);
                report.Add($"Round {round}: journal replay {replayLine}");
                report.Add($"Round {round}: from the base {baseLine}");
                report.Add($"Round {round}: the base read alone {readLine}");
                report.Add($"Round {round}: base / journal {ratio.ToString("F2", CultureInfo.InvariantCulture)}, read alone / base {readShare.ToString("F2", CultureInfo.InvariantCulture)}");
            }

            ratios.Sort();
            readShares.Sort();
            report.Add($"Base / journal over {TimedReopens} rounds: min {ratios[0]:F2}, median {ratios[TimedReopens / 2]:F2}, max {ratios[^1]:F2}");
            report.Add($"Read alone / base over {TimedReopens} rounds: min {readShares[0]:F2}, median {readShares[TimedReopens / 2]:F2}, max {readShares[^1]:F2}");
            report.Add($"Process: peak working set {Mebibytes(Process.GetCurrentProcess().PeakWorkingSet64)} MiB");
        }
        finally
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();

            foreach (var schema in schemas)
            {
                await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
                await drop.ExecuteNonQueryAsync();
            }
        }

        return report;
    }

    // A master of the store; without background work no checkpoint runs, not even at the close.
    private static async Task<EngineDatabase> OpenAsync(LatticePostgreSqlProvider provider, LatticeSchema? schema,
        bool background, bool triggers = true)
    {
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = schema,
            MemoryLimit = 4L << 30,
            OpenTimeout = TimeSpan.FromMinutes(10),
            CheckpointJournalBytes = triggers ? 64L << 20 : long.MaxValue,
            CheckpointAge = triggers ? TimeSpan.FromSeconds(5) : TimeSpan.FromDays(1),
        };

        var master = EngineDatabase.Create(options, new EngineTestInputs { DisableBackgroundMaintenance = !background });
        await master.OpenAsync();
        return master;
    }

    private static async Task<string> WriteAsync(EngineDatabase master)
    {
        var graphs = master.Set("Graph");
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();

        await Task.WhenAll(Enumerable.Range(0, Callers).Select(caller => Task.Run(async () =>
        {
            for (var first = caller * BatchSize; first < Roots; first += Callers * BatchSize)
            {
                using var batch = master.CreateWriteBatch();

                for (var id = first; id < Math.Min(first + BatchSize, Roots); id++)
                {
                    batch.Insert(Graph(graphs.EntityType, id));
                }

                await batch.CommitAsync();
            }
        })));

        var elapsed = Stopwatch.GetElapsedTime(started);
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        return $"{Callers} callers inserted {ReadSeries.Number(Roots)} graphs in {ReadSeries.Seconds(elapsed)} s, " +
            $"{(Roots / elapsed.TotalSeconds).ToString("N0", CultureInfo.InvariantCulture)} inserts/s, managed {Mebibytes(allocated)} MiB allocated, " +
            $"memory used {Mebibytes(master.GetLocalStatus().MemoryUsedBytes ?? 0)} MiB";
    }

    private static async Task<TimeSpan> CloseAsync(EngineDatabase master)
    {
        var started = Stopwatch.GetTimestamp();
        await master.CloseAsync();
        return Stopwatch.GetElapsedTime(started);
    }

    private static async Task<(TimeSpan Time, string Line)> TimedReopenAsync(LatticePostgreSqlProvider provider)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();

        await using var reopened = await OpenAsync(provider, null, background: false);

        var time = Stopwatch.GetElapsedTime(started);
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        var managed = GC.GetTotalMemory(forceFullCollection: true);
        var memory = reopened.InspectHeld();
        var native = (long)memory.GrantedSegments * memory.SegmentBytes;
        var held = reopened.Set("Graph").Enumerate().Count();

        if (held != Roots)
        {
            throw new InvalidOperationException($"A reopen holds {held} graphs of {Roots}.");
        }

        return (time, $"Ready in {time.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)} ms; managed {Mebibytes(allocated)} MiB allocated; " +
            $"holds {Mebibytes(managed)} MiB managed and {Mebibytes(native)} MiB native; {Loaded(reopened)}");
    }

    // The base streamed through the provider alone, as a reopen reads it, with nothing placed: the share of
    // the reader in a reopen from the base.
    private static async Task<(TimeSpan Time, string Line)> TimedReadAsync(LatticePostgreSqlProvider provider)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var started = Stopwatch.GetTimestamp();
        var session = await ((ILatticePersistenceProvider)provider).OpenAsync(null, AnyCatalog.Accepted, 0, CancellationToken.None);
        var rows = 0L;
        var bytes = 0L;

        try
        {
            await foreach (var row in session.ReadBaseAsync(CancellationToken.None))
            {
                rows++;
                bytes += row.Length;
            }
        }
        finally
        {
            await session.CloseAsync(CancellationToken.None);
        }

        var time = Stopwatch.GetElapsedTime(started);
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;

        if (rows != Roots)
        {
            throw new InvalidOperationException($"The base holds {rows} rows of {Roots}.");
        }

        return (time, $"in {time.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)} ms; managed {Mebibytes(allocated)} MiB allocated; {ReadSeries.Number(rows)} rows of {Mebibytes(bytes)} MiB");
    }

    private static string Loaded(EngineDatabase reopened)
    {
        var recovery = reopened.Recovery!.Value;
        return $"base {ReadSeries.Number(recovery.BaseRoots)} roots of {Mebibytes(recovery.BaseBytes)} MiB, journal {ReadSeries.Number(recovery.Entries)} entries, " +
            $"{ReadSeries.Number(recovery.AppliedChanges)} changes applied, {ReadSeries.Number(recovery.SkippedChanges)} skipped";
    }

    // The graph of the ID given, the same on every run: a title and 1 to 20 nodes, a fiftieth of the graphs
    // 100 nodes.
    private static LatticeRecord Graph(LatticeEntityType type, long id)
    {
        var random = new FixtureRandom(Seed * 1_000_003 + (ulong)id);
        var node = Schema.OwnedTypes[0];
        var count = random.Below(50) == 0 ? 100 : 1 + random.Below(20);
        var nodes = new List<LatticeOwnedValue>(count);

        for (var place = 0; place < count; place++)
        {
            nodes.Add(new LatticeOwnedValue(node)
            {
                ["Name"] = Word(random, "node-", 12),
                ["Weight"] = random.Below(1_000_000) / 1000.0,
                ["Labels"] = new[] { Word(random, "l", 8), Word(random, "l", 8) },
                ["Attributes"] = new Dictionary<string, string>
                {
                    ["colour"] = Word(random, "", 10),
                    ["owner"] = Word(random, "user-", 10),
                    ["state"] = Word(random, "", 6),
                },
            });
        }

        return new LatticeRecord(type)
        {
            ["Id"] = id,
            ["Title"] = Word(random, "graph-", 16),
            ["Nodes"] = nodes,
        };
    }

    private static string Word(FixtureRandom random, string prefix, int letters) =>
        string.Create(prefix.Length + letters, (prefix, random), static (span, state) =>
        {
            state.prefix.CopyTo(span);

            for (var place = state.prefix.Length; place < span.Length; place++)
            {
                span[place] = (char)('a' + state.random.Below(26));
            }
        });

    private static string Mebibytes(long bytes) => (bytes / 1024.0 / 1024.0).ToString("F1", CultureInfo.InvariantCulture);
}
