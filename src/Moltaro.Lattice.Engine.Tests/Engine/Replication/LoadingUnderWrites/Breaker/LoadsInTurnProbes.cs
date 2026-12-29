using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.Breaker;

// Probes against "a child that loads is lost, closed or left by its master at any step and ends with the whole database of its
// master or with nothing, its application is told the truth about every call, and neither side keeps anything of the load".
// Each turn is a load held at a place where something happens to it, twice in a row at times. The seed gives the places, the
// events and which of the two sides goes on first; the threads decide the rest.
public sealed class LoadsInTurnProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Runs = LongRun.Number("LATTICE_BREAKER_RUNS", 4);

    private static readonly int Turns = LongRun.Number("LATTICE_BREAKER_TURNS", 12);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_BREAKER_SEED", 1);

    public static TheoryData<int> Seeds => [.. Enumerable.Range(FirstSeed, Runs)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task A_load_that_ends_at_any_step_by_any_cause_leaves_a_whole_database_or_none_and_nothing_else(int seed)
    {
        await using var world = new LoadsInTurn(new Random(seed));
        try
        {
            await world.StartAsync();
            for (var turn = 0; turn < Turns; turn++)
            {
                await world.TurnAsync();
            }

            await world.EndAsync();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"Seed {seed}, after {world.Describe()}: {exception.Message}", exception);
        }

        output.WriteLine($"seed {seed}: {world.Describe()}");
    }
}
