namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "a child resumes exactly when the tail holds the change after its position, is sent every change after it
// once, and a claim holds the tail within the limits of a connected child and no longer". One thread and a controlled
// clock: a seed that fails fails again.
public sealed class RandomTailProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Seeds = int.TryParse(Environment.GetEnvironmentVariable("LATTICE_BREAKER_SEEDS"), out var given) ? given : 300;

    [Fact]
    public void A_tail_with_lost_children_holds_for_each_what_it_lacks_within_the_limits_and_nothing_else()
    {
        var (resumed, refused, revoked) = (0, 0, 0);
        for (var seed = 1; seed <= Seeds; seed++)
        {
            var model = new TailModel(seed);
            try
            {
                model.Run(steps: 400);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Seed {seed}: {exception.Message}", exception);
            }

            resumed += model.Resumed;
            refused += model.Refused;
            revoked += model.Revoked;
        }

        output.WriteLine($"{Seeds} seeds: {resumed} children resumed, {refused} needed a load, {revoked} places were revoked.");
        Assert.True(resumed > 0 && refused > 0 && revoked > 0);
    }
}
