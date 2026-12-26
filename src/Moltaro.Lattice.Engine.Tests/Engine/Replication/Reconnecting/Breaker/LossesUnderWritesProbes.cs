using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "a write submitted once runs once at most, a write told as Unavailable did not run, and a child that
// comes back holds what its master holds" (docs/design/milestone-1-engine-contract.md, "Coming back"), with losses at any
// byte of a handshake, a transaction, a request or a reply. A seed gives the failures of the links and the writes; the
// threads decide how they meet, so a run that passes has seen many meetings and not every one.
public sealed class LossesUnderWritesProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Runs = Number("LATTICE_BREAKER_RUNS", 1);

    private static readonly int Seconds = Number("LATTICE_BREAKER_SECONDS", 2);

    private static readonly int FirstSeed = Number("LATTICE_BREAKER_SEED", 1);

    public static TheoryData<int> Seeds => [.. Enumerable.Range(FirstSeed, Runs)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public Task Every_write_runs_once_or_not_at_all_as_its_caller_was_told_and_every_child_holds_what_its_master_holds(int seed) =>
        RunAsync(new WritesOverLosses(seed));

    // The store takes its time, so that a child is back and repeats a write while the first attempt still runs; at times it
    // refuses, or commits and loses the answer.
    [Theory]
    [MemberData(nameof(Seeds))]
    public Task The_same_holds_beside_a_store_that_is_slow_and_refuses_and_loses_its_answers(int seed)
    {
        var store = new ControlledProvider();
        return RunAsync(new WritesOverLosses(seed, store), () => Disturb(store, new Random(seed)), () => Leave(store));
    }

    // From here on: the first items are there already.
    private static void Disturb(ControlledProvider store, Random random)
    {
        store.LookingUp = token => TakeAsync(random, "The lookup was refused.", token);
        store.Committing = token => TakeAsync(random, "The commit was refused.", token);
        store.Committed = () =>
        {
            if (random.Next(60) == 0)
            {
                throw new IOException("The answer of the commit was lost.");
            }
        };
    }

    // The store is opened again to compare what it holds.
    private static void Leave(ControlledProvider store)
    {
        store.LookingUp = null;
        store.Committing = null;
        store.Committed = null;
    }

    private async Task RunAsync(WritesOverLosses world, Action? disturb = null, Action? leave = null)
    {
        await using (world)
        {
            await world.StartAsync();
            disturb?.Invoke();
            await world.RunAsync(TimeSpan.FromSeconds(Seconds));
            leave?.Invoke();
            output.WriteLine(world.Describe());
            await world.ExpectAsync();
            Assert.True(world.Unknown > 0, $"No reply was lost: {world.Describe()}.");
        }
    }

    // The engine makes these calls one at a time.
    private static async Task TakeAsync(Random random, string refusal, CancellationToken token)
    {
        if (random.Next(3) == 0)
        {
            await Task.Delay(random.Next(1, 20), token);
        }

        if (random.Next(60) == 0)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable, refusal);
        }
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;
}
