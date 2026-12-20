using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.PostgreSql;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Persistence;

// The scenario durable-reopen: what a Durable master on PostgreSQL takes to write the 100,000 users of the
// scalar form of the reference fixture, and to open again from what it stored.
//
// Writes: 16 callers insert the users by name, each its own share, each insert awaited before its next, so
// that the master forms groups of several writes; then one caller inserts 2,000 more. Each is timed and
// reported as inserts per second. Then one checkpoint saves the base, timed and with the slots of the root
// table it scanned for changed roots, so that every reopen loads the whole base and no journal after it.
//
// Reopen: the master is closed and opened again five times from the same store, each timed from the call
// of OpenAsync to its end, which is Ready, and checked to hold every user; each reports what it loaded
// from the base and from the journal.
//
// The database is the one LATTICE_MEASURE_POSTGRES names, which the caller provides and discards; each run
// writes into a PostgreSQL schema of its own.
internal static class DurableReopenScenario
{
    public const string Name = "durable-reopen";

    private const int Callers = 16;

    private const int SingleCallerInserts = 2_000;

    private const int TimedReopens = 5;

    public static async Task<IReadOnlyList<string>> RunAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("LATTICE_MEASURE_POSTGRES");

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("durable-reopen needs LATTICE_MEASURE_POSTGRES, a connection string to a disposable database.");
        }

        var schema = LatticeSchema.Compile(ReferenceFixture.ScalarSchemaJson(unique: false));
        var records = ReferenceFixture.Generate(schema).ToList();
        var users = records.Where(record => record.EntityType.Name == "User").ToList();
        var provider = new LatticePostgreSqlProvider(connectionString, $"lattice_reopen_{Guid.NewGuid():N}");
        var report = new List<string>
        {
            $"Fixture: the scalar form without its Unique marks, seed {ReferenceFixture.Seed}, {ReadSeries.Number(records.Count)} records, digest {ReferenceFixture.Digest(records)}",
        };

        await using (var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = provider, Schema = schema }))
        {
            var byName = master.Set("User");
            var many = Stopwatch.StartNew();

            await Task.WhenAll(Enumerable.Range(0, Callers).Select(caller => Task.Run(async () =>
            {
                for (var place = caller; place < users.Count; place += Callers)
                {
                    await byName.InsertAsync(users[place]);
                }
            })));

            many.Stop();
            report.Add($"Writes: {Callers} callers inserted {ReadSeries.Number(users.Count)} users in {ReadSeries.Seconds(many.Elapsed)} s, {Rate(users.Count, many.Elapsed)} inserts/s");

            var one = Stopwatch.StartNew();

            for (var key = users.Count + 1L; key <= users.Count + SingleCallerInserts; key++)
            {
                await byName.InsertAsync(Copy(users[(int)(key % users.Count)], key));
            }

            one.Stop();
            report.Add($"Writes: 1 caller inserted {ReadSeries.Number(SingleCallerInserts)} users in {ReadSeries.Seconds(one.Elapsed)} s, {Rate(SingleCallerInserts, one.Elapsed)} inserts/s");

            var checkpoint = Stopwatch.StartNew();
            var saved = await ((EngineDatabase)master).CheckpointAsync();
            checkpoint.Stop();
            report.Add($"Checkpoint: position {saved.Position}, {ReadSeries.Number(saved.Roots)} roots in {saved.Saves} saves, {saved.Removed} removed, " +
                $"{ReadSeries.Number(((EngineDatabase)master).CheckpointScannedSlots)} slots scanned, in {ReadSeries.Seconds(checkpoint.Elapsed)} s");
        }

        var expected = users.Count + SingleCallerInserts;
        var times = new List<TimeSpan>();

        for (var reopen = 1; reopen <= TimedReopens; reopen++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var started = Stopwatch.GetTimestamp();

            await using var reopened = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = provider });

            var time = Stopwatch.GetElapsedTime(started);
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            var held = reopened.Set("User").Enumerate().Count();

            if (held != expected)
            {
                throw new InvalidOperationException($"Reopen {reopen} holds {held} users of {expected}.");
            }

            var recovery = ((EngineDatabase)reopened).Recovery!.Value;
            times.Add(time);
            report.Add($"Reopen {reopen}: Ready in {Milliseconds(time)} ms; managed {Mebibytes(allocated)} MiB allocated during the open; " +
                $"base {ReadSeries.Number(recovery.BaseRoots)} roots of {Mebibytes(recovery.BaseBytes)} MiB, journal {ReadSeries.Number(recovery.Entries)} entries");
        }

        times.Sort();
        report.Add($"Time from open to Ready over {TimedReopens} reopens: min {Milliseconds(times[0])} ms, median {Milliseconds(times[TimedReopens / 2])} ms, max {Milliseconds(times[^1])} ms");
        report.Add($"Process: peak working set {Mebibytes(Process.GetCurrentProcess().PeakWorkingSet64)} MiB");

        return report;
    }

    // A user of the fixture with another key, for the inserts of the single caller.
    private static LatticeRecord Copy(LatticeRecord template, long key)
    {
        var user = new LatticeRecord(template.EntityType);

        foreach (var field in template.EntityType.Fields)
        {
            user[field.Name] = template[field.Name];
        }

        user[template.EntityType.PrimaryKey[0].Name] = key;

        return user;
    }

    private static string Rate(int count, TimeSpan elapsed) => (count / elapsed.TotalSeconds).ToString("N0", CultureInfo.InvariantCulture);

    private static string Milliseconds(TimeSpan time) => time.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);

    private static string Mebibytes(long bytes) => (bytes / 1024.0 / 1024.0).ToString("F1", CultureInfo.InvariantCulture);
}
