using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "each loss and each failed attempt takes the next step, and the ladder begins again only after a connection
// that stood for LongestReconnectPause" (docs/design/milestone-1-engine-contract.md, "Coming back"), with connections that
// end at any byte after the master accepted them. The clock of the pauses moves only here; a seed gives the steps.
public sealed class AttemptLadderProbes(ITestOutputHelper output)
{
    private static readonly TimeSpan Shortest = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    // Raised by hand for a long run.
    private static readonly int Runs = Number("LATTICE_BREAKER_RUNS", 1);

    private static readonly int FirstSeed = Number("LATTICE_BREAKER_SEED", 1);

    [Fact]
    public async Task A_child_lost_at_any_byte_after_it_was_accepted_makes_one_attempt_for_each_pause_of_its_ladder()
    {
        var (attempts, again) = (0, 0);
        for (var seed = FirstSeed; seed < FirstSeed + Runs; seed++)
        {
            try
            {
                var (made, begun) = await ClimbAsync(seed);
                attempts += made;
                again += begun;
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Seed {seed}: {exception.Message}", exception);
            }
        }

        output.WriteLine($"{Runs} seeds from {FirstSeed}: {attempts} attempts, and the ladder began again {again} times.");
        Assert.True(again > 0);
    }

    private static async Task<(int Attempts, int Again)> ClimbAsync(int seed)
    {
        var random = new Random(seed);
        var time = new ControlledTime();
        var again = 0;
        await using var master = await OpenMasterAsync();
        await InsertAsync(master, 1);
        await using var link = FailingLink.Start(master.ListenUri!, seed, TimeSpan.FromMilliseconds(30));
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(link.Address, Shortest, Longest), new EngineTestInputs { DeliveryTime = time });

        // The next pause, and none before the attempt that comes at once.
        TimeSpan? pause = null;
        var attempts = 1;
        for (var step = 0; step < 25; step++)
        {
            if (random.Next(2) == 0)
            {
                await InsertAsync(master, 10 + step);
            }

            link.Fail();
            for (var losses = random.Next(1, 8); losses > 0; losses--)
            {
                await AttemptAsync();
            }

            await PausedAsync();
            link.Mend();
            await AttemptAsync();
            await Eventually.HoldsAsync(() => child.GetLocalStatus().Connection == LatticeConnectionStateEnum.Connected, () => $"The child does not follow its master. {Describe()}");
            await Eventually.AtAsync(child, master.Position);
            var stood = random.Next(5) switch
            {
                0 => Longest - Tick,
                1 => Longest,
                2 => Longest + Tick,
                3 => random.NextDouble() * Longest,
                _ => (1 + random.NextDouble()) * Longest,
            };
            Pass(stood);
            if (stood >= Longest)
            {
                pause = null;
                again++;
            }
        }

        return (attempts, again);

        // The connection that failed last is over, and the child waits for its next attempt.
        async Task PausedAsync()
        {
            await Eventually.HoldsAsync(() => link.Connections > attempts || time.HasTimerDueIn(pause!.Value),
                () => $"The child does not pause for {pause} after {attempts} attempts. {Describe()}");
            Assert.True(link.Connections == attempts, $"The child tried again before its pause of {pause} was over. {Describe()}");
        }

        // Exactly one, at the end of the pause that is next.
        async Task AttemptAsync()
        {
            if (pause is { } waited)
            {
                await PausedAsync();
                Pass(waited - Tick);
                Assert.True(time.HasTimerDueIn(Tick), $"The child ended its pause of {waited} early. {Describe()}");
                Pass(Tick);
            }

            attempts++;
            await Eventually.HoldsAsync(() => link.Connections >= attempts, () => $"The child did not try after {pause?.ToString() ?? "a loss, at once"}. {Describe()}");
            pause = pause is { } last ? (2 * last < Longest ? 2 * last : Longest) : Shortest;
        }

        string Describe() => $"{link.Connections} attempts, {attempts} expected.";

        void Pass(TimeSpan passed)
        {
            time.Advance(passed);
            time.DeliverDueTimers();
        }
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;
}
