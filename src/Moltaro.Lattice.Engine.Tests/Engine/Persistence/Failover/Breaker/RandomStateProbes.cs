namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.Breaker;

// Probes against "a write that expects a state succeeds on that state and on no other, whichever master made it"
// (docs/design/write-path.md, "What the executor does"), over random writes of every kind, repeats, checkpoints with writes
// and copies in their middle, and failovers and failbacks between copies of one store. A seed gives the steps and the random
// halves of the leaderships.
public sealed class RandomStateProbes
{
    private const int Rounds = 25;

    private const int StepsBetweenChecks = 6;

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 8)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task A_state_keeps_its_revision_and_version_on_every_node_and_a_write_that_expects_it_succeeds_only_while_the_entity_is_in_it(int seed)
    {
        await using var world = new StateWorld(new Random(seed));
        await world.StartAsync();
        for (var round = 0; round < Rounds; round++)
        {
            for (var step = 0; step < StepsBetweenChecks; step++)
            {
                await world.StepAsync().WaitAsync(TestWait.Bound);
            }

            await world.CheckAsync().WaitAsync(TestWait.Bound);
        }

        await world.FinishAsync().WaitAsync(TestWait.Bound);

        Assert.True(
            world is { Succeeded: > 0, Conflicted: > 0, ToldApartByTheLeadershipAlone: > 0, Repeated: > 0, FromTheJournalAlone: > 0, FromTheBaseAlone: > 0, FromBoth: > 0 },
            $"The seed {seed} met too little: {world.Succeeded} writes succeeded and {world.Conflicted} conflicted, {world.ToldApartByTheLeadershipAlone} of them on a state of the same number, " +
            $"{world.Repeated} were repeats, and {world.FromTheJournalAlone}, {world.FromTheBaseAlone} and {world.FromBoth} opens read the journal, the base and both.");
    }
}
