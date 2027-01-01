using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Scenarios.Timing;
using Moltaro.Lattice.PostgreSql;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Options;
using Npgsql;

namespace Moltaro.Lattice.Measurements.Scenarios.Persistence;

// The scenario durable-write: the latency of one durable write through PostgreSQL. A Durable master with the
// default options inserts users of the scalar form of the reference fixture by name, from one caller that
// awaits each insert before the next, so that every write waits for a commit of its own. After a warm-up of
// WarmUp inserts, Timed inserts are each timed alone, from the call to the end of its await, and the scenario
// reports p50, p90, p99 and the maximum of a write, with their count. The background checkpoint runs as by
// default, so a write that meets it is in the figures. Two more series repeat this, each on a master of its
// own: one with an OperationSubmitting that does nothing, the cost of a write whose ID the application saves;
// one beside a second caller that asks GetOperationStatusAsync for the last write of the warm-up, one request
// after another, which reports the time of a request too.
//
// The database is the one LATTICE_MEASURE_POSTGRES names, which the caller provides and discards; each series
// writes into a PostgreSQL schema of its own and drops it at the end.
internal static class DurableWriteScenario
{
    public const string Name = "durable-write";

    private const int WarmUp = 1_000;

    private const int Timed = 10_000;

    public static async Task<IReadOnlyList<string>> RunAsync()
    {
        var connectionString = ConnectionString(Name);

        var schema = LatticeSchema.Compile(ReferenceFixture.ScalarSchemaJson(unique: false));
        var users = ReferenceFixture.Generate(schema).Where(record => record.EntityType.Name == "User").Take(WarmUp + Timed).ToList();
        var report = new List<string>
        {
            $"Fixture: the first {ReadSeries.Number(users.Count)} users of the scalar form without its Unique marks, seed {ReferenceFixture.Seed}",
        };

        report.AddRange(await SeriesAsync(connectionString, schema, users, "Durable insert", null, polled: false));
        report.AddRange(await SeriesAsync(connectionString, schema, users, "Durable insert with OperationSubmitting set", _ => { }, polled: false));
        report.AddRange(await SeriesAsync(connectionString, schema, users, "Durable insert beside a caller of GetOperationStatusAsync", null, polled: true));

        return report;
    }

    // The disposable database a scenario writes to, which the caller of the program names.
    internal static string ConnectionString(string scenario)
    {
        var connectionString = Environment.GetEnvironmentVariable("LATTICE_MEASURE_POSTGRES");

        return string.IsNullOrWhiteSpace(connectionString)
            ? throw new InvalidOperationException($"{scenario} needs LATTICE_MEASURE_POSTGRES, a connection string to a disposable database.")
            : connectionString;
    }

    // Drops the PostgreSQL schema of a series.
    internal static async Task DropAsync(string connectionString, string store)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{store}\" CASCADE", connection);
        await drop.ExecuteNonQueryAsync();
    }

    private static async Task<IReadOnlyList<string>> SeriesAsync(string connectionString, LatticeSchema schema,
        IReadOnlyList<LatticeRecord> users, string label, Action<LatticeOperationId>? submitting, bool polled)
    {
        var store = $"lattice_write_{Guid.NewGuid():N}";
        var times = new long[Timed];

        try
        {
            await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceProvider = new LatticePostgreSqlProvider(connectionString, store),
                Schema = schema,
                OperationSubmitting = submitting,
            });

            var byName = master.Set("User");
            var lastOfWarmUp = default(LatticeOperationId);

            for (var index = 0; index < WarmUp; index++)
            {
                lastOfWarmUp = (await byName.InsertAsync(users[index])).OperationId;
            }

            using var writesDone = new CancellationTokenSource();
            var polls = polled ? PollAsync(master, lastOfWarmUp, writesDone.Token) : Task.FromResult(new List<long>());
            var series = Stopwatch.StartNew();

            for (var index = 0; index < Timed; index++)
            {
                var started = Stopwatch.GetTimestamp();

                await byName.InsertAsync(users[WarmUp + index]);
                times[index] = Stopwatch.GetTimestamp() - started;
            }

            series.Stop();
            await writesDone.CancelAsync();
            var pollTimes = (await polls).ToArray();
            Array.Sort(times);
            Array.Sort(pollTimes);

            var lines = new List<string>
            {
                $"{label}, 1 caller, each awaited before the next: {ReadSeries.Number(Timed)} writes after a warm-up of {ReadSeries.Number(WarmUp)}, " +
                    $"in {series.Elapsed.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)} s",
                $"Per write: {Figures(times)}",
            };

            if (polled)
            {
                lines.Add($"Per status request, {ReadSeries.Number(pollTimes.Length)} made: {Figures(pollTimes)}");
            }

            return lines;
        }
        finally
        {
            await DropAsync(connectionString, store);
        }
    }

    // One request after another until the writes are done, each timed from the call to the end of its await.
    private static async Task<List<long>> PollAsync(ILatticeDatabase master, LatticeOperationId id, CancellationToken writesDone)
    {
        await Task.Yield();
        var times = new List<long>();

        while (!writesDone.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();

            await master.GetOperationStatusAsync(id);
            times.Add(Stopwatch.GetTimestamp() - started);
        }

        return times;
    }

    private static string Figures(long[] sorted) =>
        $"p50 {Microseconds(Percentile(sorted, 0.50))}, p90 {Microseconds(Percentile(sorted, 0.90))}, " +
        $"p99 {Microseconds(Percentile(sorted, 0.99))}, max {Microseconds(sorted[^1])}";

    // The nearest-rank percentile of sorted times.
    internal static long Percentile(long[] sorted, double fraction) =>
        sorted[Math.Max(0, (int)Math.Ceiling(fraction * sorted.Length) - 1)];

    internal static string Microseconds(long ticks) =>
        $"{(ticks * 1_000_000.0 / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture)} µs";
}
