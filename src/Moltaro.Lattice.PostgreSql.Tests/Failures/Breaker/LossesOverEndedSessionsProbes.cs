using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Breaker;

// Probes against "a write submitted once runs once at most, and as its caller was told" across both connections it
// depends on: children lose their master at any byte, and the server ends the session of the master, which takes its store
// back while they are away. A seed gives the failures and the writes; the threads and the server decide how they meet.
public sealed class LossesOverEndedSessionsProbes(PostgreSqlDatabase database, ITestOutputHelper output) : IClassFixture<PostgreSqlDatabase>
{
    // Raised by hand for a long run.
    private static readonly int Runs = Number("LATTICE_BREAKER_RUNS", 1);

    private static readonly int Seconds = Number("LATTICE_BREAKER_SECONDS", 3);

    private static readonly int FirstSeed = Number("LATTICE_BREAKER_SEED", 1);

    public static TheoryData<int> Seeds => [.. Enumerable.Range(FirstSeed, Runs)];

    [PostgreSqlTheory]
    [MemberData(nameof(Seeds))]
    public async Task Every_write_runs_once_or_not_at_all_as_its_caller_was_told_and_master_children_and_store_agree(int seed)
    {
        output.WriteLine($"Seed {seed}.");
        var store = $"losses_{seed}";
        await using var world = new WritesOverLosses(seed, database.Provider(store));
        await world.StartAsync();
        using var written = new CancellationTokenSource();
        var ending = EndSessionsAsync(store, new Random(seed), written.Token);
        try
        {
            await world.RunAsync(TimeSpan.FromSeconds(Seconds));
        }
        finally
        {
            await written.CancelAsync();
        }

        var ended = await ending;
        output.WriteLine($"{world.Describe()}, and {ended} sessions of the master were ended.");
        await world.ExpectAsync();
        Assert.True(world.Unknown > 0 && ended > 0, "No reply was lost, or no session was ended.");
    }

    // Ends the session of the master now and then until the writes have ended: how many. The master may have none at that moment.
    private async Task<int> EndSessionsAsync(string store, Random random, CancellationToken written)
    {
        var ended = 0;
        while (!written.IsCancellationRequested)
        {
            await Task.Delay(random.Next(50, 700), written).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!written.IsCancellationRequested && await database.EndLeadershipAsync(store))
            {
                ended++;
            }
        }

        return ended;
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;
}
