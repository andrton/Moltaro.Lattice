namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "a child goes on only at a master that holds everything it holds and loads again at every other one, and a
// wait for a position ends well only where its write is applied" (docs/decisions, the positions and leaderships), with the waits begun before the loss. A
// seed gives the steps; while a child comes back its master is written to at times, and the threads decide which is first.
public sealed class ReturningChildrenProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Runs = Number("LATTICE_BREAKER_RUNS", 1);

    private static readonly int FirstSeed = Number("LATTICE_BREAKER_SEED", 1);

    // A seed can miss a case when the threads take another turn, so the probe goes on until it has met each, up to here.
    private const int MostSeeds = 20;

    [Fact]
    public async Task A_child_led_to_masters_of_other_copies_goes_on_only_where_its_writes_are_held_and_its_waits_never_lie()
    {
        var (resumed, reloaded, done, never, atOnce) = (0, 0, 0, 0, 0);
        var seed = FirstSeed;
        for (; seed < FirstSeed + Runs || (!MetEach() && seed < FirstSeed + MostSeeds); seed++)
        {
            await using var world = new ReturningChildrenWorld(new Random(seed));
            try
            {
                await world.StartAsync();
                for (var step = 0; step < 40; step++)
                {
                    await world.StepAsync();
                }
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Seed {seed}: {exception.Message}", exception);
            }

            resumed += world.Resumed;
            reloaded += world.Reloaded;
            done += world.WaitsDone;
            never += world.WaitsRefused;
            atOnce += world.RefusedAtOnce;
        }

        var met = $"{seed - FirstSeed} seeds: {resumed} returns resumed, {reloaded} loaded again; {done} waits ended well, {never} never will, and {atOnce} were refused at the call.";
        output.WriteLine(met);
        Assert.True(MetEach(), $"The probe did not meet each case. {met}");

        bool MetEach() => resumed > 0 && reloaded > 0 && done > 0 && never > 0;
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;
}
