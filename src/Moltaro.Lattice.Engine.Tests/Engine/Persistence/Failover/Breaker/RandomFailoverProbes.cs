namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.Breaker;

// Probes against "a wait is done only on a node that holds the write the position names, and is refused
// only where that write is not and will not be" (docs/decisions/session-consistency.md, "A position names its
// leadership"), over random sequences of opens, opens that fail once they took the store, closes, copies of a store that
// other masters go on with, and children that lose their master. A seed gives the steps; the numbers of the leaderships
// are the engine's own.
public sealed class RandomFailoverProbes
{
    private const int Rounds = 30;

    private const int StepsBetweenChecks = 5;

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 8)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task A_position_is_done_on_every_node_that_holds_its_write_and_on_no_other_through_failovers_and_failbacks(int seed)
    {
        await using var world = new FailoverWorld(new Random(seed));
        await world.StartAsync();
        for (var round = 0; round < Rounds; round++)
        {
            for (var step = 0; step < StepsBetweenChecks; step++)
            {
                await world.StepAsync();
            }

            await world.CheckAsync();
        }

        Assert.True(world.Done > 0 && world.Refused > 0 && world.Waiting > 0,
            $"The seed {seed} met too little: {world.Done} waits were done, {world.Refused} refused and {world.Waiting} left waiting.");
    }
}
