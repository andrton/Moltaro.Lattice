namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Probes against "whatever ends its loads, and in whatever order, a child says why it is not back, refuses or holds its reads
// by the time of the whole reload, and ends with the data of one master alone". Each load ends by another cause, in an order
// that the seed gives, and a model of the reasons of LatticeStatusReasonEnum says after each one what the status has to be.
public sealed class FailuresInTurnProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Runs = Number("LATTICE_BREAKER_RUNS", 8);

    private static readonly int Failures = Number("LATTICE_BREAKER_FAILURES", 4);

    private static readonly int FirstSeed = Number("LATTICE_BREAKER_SEED", 1);

    public static TheoryData<int> Seeds => [.. Enumerable.Range(FirstSeed, Runs)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task A_child_whose_loads_fail_for_several_causes_in_turn_says_each_of_them_and_ends_with_one_database(int seed)
    {
        var random = new Random(seed);
        await using var world = await FailuresInTurn.OpenAsync(isPatient: random.Next(2) == 0);
        try
        {
            for (var failure = 1 + random.Next(Failures); failure > 0 && !world.IsFaulted; failure--)
            {
                // Its memory more often than the others, because two of those end the child.
                var kind = random.Next(5) == 0 ? "memory" : FailuresInTurn.Kinds[random.Next(FailuresInTurn.Kinds.Count)];
                await world.FailAsync(kind, byOther: random.Next(3) == 0);
            }

            if (random.Next(5) == 0 && !world.IsFaulted)
            {
                await world.CloseAsync();
            }
            else
            {
                await world.EndAsync(byOther: random.Next(3) == 0);
            }
        }
        catch
        {
            output.WriteLine($"seed {seed}: {world.Describe()}");
            throw;
        }

        output.WriteLine($"seed {seed}: {world.Describe()}");
    }

    // The reason that a refusal gave holds until a master answers again. The answer of the right one is that, also when the
    // connection is lost before the load it leads to begins.
    [Theory]
    [InlineData("name")]
    [InlineData("schema")]
    public async Task A_child_that_was_refused_does_not_say_so_any_more_once_a_master_has_accepted_it(string refusal)
    {
        await using var world = await FailuresInTurn.OpenAsync(isPatient: false);
        await world.FailAsync(FailuresInTurn.LostAt(ReloadMomentEnum.Loading), byOther: false);
        await world.FailAsync(refusal, byOther: false);

        await world.FailAsync(FailuresInTurn.LostAt(ReloadMomentEnum.Accepted), byOther: false);

        await world.EndAsync(byOther: false);
    }

    private static int Number(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var given) ? given : otherwise;
}
