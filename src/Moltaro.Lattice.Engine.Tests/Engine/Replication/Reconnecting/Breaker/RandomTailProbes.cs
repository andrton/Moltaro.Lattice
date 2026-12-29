using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "a child resumes exactly when the tail holds the change after its position, is sent every change after it
// once, and a claim holds the tail within the limits of a connected child and no longer", and against "a child that loads
// is given up for the bytes it keeps, to the byte, and never for its time, which counts from the end of its load". One
// thread and a controlled clock: a seed that fails fails again.
public sealed class RandomTailProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Seeds = LongRun.Number("LATTICE_BREAKER_SEEDS", 300);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_BREAKER_SEED", 1);

    [Fact]
    public async Task A_tail_with_lost_children_holds_for_each_what_it_lacks_within_the_limits_and_nothing_else()
    {
        // Seconds of work without one wait.
        await OwnThread.Run(() =>
        {
            var (resumed, refused, revoked) = (0, 0, 0);
            var (loaded, lostInBase, lostInBuild, revokedLoads, atTheLimit) = (0, 0, 0, 0, 0);
            for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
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
                loaded += model.Loaded;
                lostInBase += model.LostInBase;
                lostInBuild += model.LostInBuild;
                revokedLoads += model.RevokedLoads;
                atTheLimit += model.AtTheLimit;
            }

            output.WriteLine($"{Seeds} seeds from {FirstSeed}: {resumed} children resumed, {refused} needed a load, {revoked} places were revoked.");
            output.WriteLine($"{loaded} loads became Ready, {lostInBase} were lost in the base and {lostInBuild} after it, {revokedLoads} were revoked for their bytes, and {atTheLimit} steps kept exactly the limit for one.");
            Assert.True(Seeds < 100 || (resumed > 0 && refused > 0 && revoked > 0));
            Assert.True(Seeds < 100 || (loaded > 0 && lostInBase > 0 && lostInBuild > 0 && revokedLoads > 0 && atTheLimit > 0));
        });
    }
}
