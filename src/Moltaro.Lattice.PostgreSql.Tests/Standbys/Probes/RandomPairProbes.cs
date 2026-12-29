using System.Globalization;
using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// Random faults of a pair under many writers (PairRun): a write told as done is on the promoted standby, one that was only ever
// refused never is, and each ran once. The seed, which the output names, decides the faults, their order and their length.
// Which statement each fault meets is left to chance, so a seed that failed can pass the next time.
public sealed class RandomPairProbes(ITestOutputHelper output)
{
    // The seeds of a longer search, or of one failure: "first:count".
    private const string SeedsVariable = "LATTICE_PAIR_SEEDS";

    // The standby is promoted beside the first server, which runs on for a while with writes under way. A provider that took an
    // unconfirmed commit for a success or for a rollback failed with it in both ways.
    private const int DefaultSeed = 203;

    private static readonly TimeSpan RunBound = 6 * TestWait.Bound;

    [PostgreSqlFact]
    public async Task What_the_writers_were_told_is_true_on_the_promoted_standby_after_random_faults_of_the_pair()
    {
        var given = Environment.GetEnvironmentVariable(SeedsVariable)?.Split(':').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
        var (first, count) = given is [var start, var number] ? (start, number) : (DefaultSeed, 1);
        var failures = new List<string>();
        for (var seed = first; seed < first + count; seed++)
        {
            var run = new PairRun(seed);
            var failure = await Record.ExceptionAsync(() => run.PlayAsync().WaitAsync(RunBound));
            output.WriteLine($"Seed {seed}: {(failure is null ? "passed" : "FAILED")}. {run.Counted}");
            if (failure is not null)
            {
                // At once as well: the other seeds of the process can take long.
                failures.Add($"Seed {seed}:\n{run.Steps}\n{run.Counted}\n{failure}\n");
                output.WriteLine(failures[^1]);
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
