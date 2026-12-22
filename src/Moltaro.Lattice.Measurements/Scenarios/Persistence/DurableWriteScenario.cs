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
// default, so a write that meets it is in the figures. A second series repeats this on a master of its own
// with an OperationSubmitting that does nothing, the cost of a write whose ID the application saves.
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
        var connectionString = Environment.GetEnvironmentVariable("LATTICE_MEASURE_POSTGRES");

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException($"{Name} needs LATTICE_MEASURE_POSTGRES, a connection string to a disposable database.");
        }

        var schema = LatticeSchema.Compile(ReferenceFixture.ScalarSchemaJson(unique: false));
        var users = ReferenceFixture.Generate(schema).Where(record => record.EntityType.Name == "User").Take(WarmUp + Timed).ToList();
        var report = new List<string>
        {
            $"Fixture: the first {ReadSeries.Number(users.Count)} users of the scalar form without its Unique marks, seed {ReferenceFixture.Seed}",
        };

        report.AddRange(await SeriesAsync(connectionString, schema, users, "Durable insert", null));
        report.AddRange(await SeriesAsync(connectionString, schema, users, "Durable insert with OperationSubmitting set", _ => { }));

        return report;
    }

    private static async Task<IReadOnlyList<string>> SeriesAsync(string connectionString, LatticeSchema schema,
        IReadOnlyList<LatticeRecord> users, string label, Action<LatticeOperationId>? submitting)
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

            for (var index = 0; index < WarmUp; index++)
            {
                await byName.InsertAsync(users[index]);
            }

            var series = Stopwatch.StartNew();

            for (var index = 0; index < Timed; index++)
            {
                var started = Stopwatch.GetTimestamp();

                await byName.InsertAsync(users[WarmUp + index]);
                times[index] = Stopwatch.GetTimestamp() - started;
            }

            series.Stop();
            Array.Sort(times);

            return
            [
                $"{label}, 1 caller, each awaited before the next: {ReadSeries.Number(Timed)} writes after a warm-up of {ReadSeries.Number(WarmUp)}, " +
                    $"in {series.Elapsed.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)} s",
                $"Per write: p50 {Microseconds(Percentile(times, 0.50))}, p90 {Microseconds(Percentile(times, 0.90))}, " +
                    $"p99 {Microseconds(Percentile(times, 0.99))}, max {Microseconds(times[^1])}",
            ];
        }
        finally
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{store}\" CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    // The nearest-rank percentile of sorted times.
    private static long Percentile(long[] sorted, double fraction) =>
        sorted[Math.Max(0, (int)Math.Ceiling(fraction * sorted.Length) - 1)];

    private static string Microseconds(long ticks) =>
        $"{(ticks * 1_000_000.0 / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture)} µs";
}
