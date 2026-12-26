using System.Collections.Concurrent;
using System.Globalization;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// Random masters whose writes and checkpoints, small and large, meet a refusal of the store and a fault of the network
// at a random point (TransferRun). A write told as successful is in the store once, one told as refused never is, a
// refused group is sent once, every call to the store ends in time, and the master stays Ready and writes on.
public sealed class RandomTransferProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The seeds of a longer search, or of one failure: "first:count".
    private const string SeedsVariable = "LATTICE_TRANSFER_SEEDS";

    private const int Masters = 3;

    private static readonly TimeSpan RunBound = TimeSpan.FromMinutes(4);

    [PostgreSqlFact]
    public async Task Every_write_is_in_the_store_as_its_caller_was_told_after_refusals_and_faults_at_any_point_of_a_transfer()
    {
        var given = Environment.GetEnvironmentVariable(SeedsVariable)?.Split(':').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
        var (first, count) = given is [var start, var number] ? (start, number) : (Random.Shared.Next(1_000_000), Masters);
        var failures = new ConcurrentQueue<string>();
        var seen = new ConcurrentDictionary<string, int>();

        // Masters that share a slow path to the store take the time of each other, so only a longer search runs them together.
        var together = given is null ? 1 : 3;
        await Parallel.ForEachAsync(Enumerable.Range(first, count), new ParallelOptions { MaxDegreeOfParallelism = together }, async (seed, _) =>
        {
            // Every other server logs the duration of its statements, as one in production does for the slow ones: a cancel that
            // comes while a commit is written to the disk then answers a commit that stood with an error.
            var run = new TransferRun(database.ConnectionString, seed, logging: seed % 2 == 0);
            var failure = await Record.ExceptionAsync(() => run.PlayAsync().WaitAsync(RunBound));
            foreach (var (what, times) in run.Seen.ToArray())
            {
                seen.AddOrUpdate(what, times, (_, before) => before + times);
            }

            if (failure is not null)
            {
                failures.Enqueue($"Seed {seed}:\n{string.Join("\n", run.Steps.ToArray())}\nCalls: {run.Calls}\n{failure}\n");
                return;
            }

            await run.DropAsync();
        });

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Seeds {first} to {first + count - 1}: {string.Join(", ", seen.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {pair.Value}"))}");
        Assert.True(failures.IsEmpty, string.Join("\n", failures));
    }
}
