namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "a child goes on only at a master that holds everything it holds, and a wait for a position ends well only
// where its write is applied" (docs/decisions, the positions and leaderships), with the waits begun before the loss. A
// seed gives the steps; while a child comes back its master is written to at times, and the threads decide which is first.
public sealed class ReturningChildrenProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Runs = Number("LATTICE_BREAKER_RUNS", 1);

    private static readonly int FirstSeed = Number("LATTICE_BREAKER_SEED", 1);

    [Fact]
    public async Task A_child_led_to_masters_of_other_copies_goes_on_only_where_its_writes_are_held_and_its_waits_never_lie()
    {
        var (resumed, refused, done, never, atOnce) = (0, 0, 0, 0, 0);
        for (var seed = FirstSeed; seed < FirstSeed + Runs; seed++)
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
            refused += world.Refused;
            done += world.WaitsDone;
            never += world.WaitsRefused;
            atOnce += world.RefusedAtOnce;
        }

        output.WriteLine($"{Runs} seeds: {resumed} returns resumed, {refused} were refused; {done} waits ended well, {never} never will, and {atOnce} were refused at the call.");

        // The default seed has each of them; another one alone may miss one.
        Assert.True(resumed > 0 && refused > 0 && done > 0 && never > 0);
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;
}
