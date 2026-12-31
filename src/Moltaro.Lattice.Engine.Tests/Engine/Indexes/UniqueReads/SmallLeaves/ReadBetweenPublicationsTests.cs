using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// A read by the full key of a unique index stops at each of its steps, and at each the publications of its node go on by what
// a seed draws: they hand the value on, free it, split, merge and empty the leaves about it, and stand between their own
// steps (SteppedRead). Its answer is what was so at a position during it, and it ends once nothing is written any more.
// LATTICE_STEP_SEEDS and LATTICE_STEP_FIRST_SEED size a long run.
public sealed class ReadBetweenPublicationsTests(ITestOutputHelper output)
{
    private const int ReadsOfASeed = 150;

    private static readonly int Seeds = LongRun.Number("LATTICE_STEP_SEEDS", 2);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_STEP_FIRST_SEED", 1);

    public static TheoryData<string> Nodes => [.. LeafNodes.Names];

    [Theory]
    [MemberData(nameof(Nodes))]
    public async Task Read_answers_what_was_so_at_a_position_during_it_whatever_is_published_between_its_steps(string node)
    {
        var (absent, handedOn) = (0, 0);

        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            await using var reads = await SteppedRead.OpenAsync(node, seed, ReadsOfASeed);

            for (var number = 0; number < ReadsOfASeed; number++)
            {
                await reads.ReadAsync(number, BerthRead.Forms[number % BerthRead.Forms.Length]);
            }

            output.WriteLine($"The {node}, seed {seed}: {ReadsOfASeed} reads, {reads.Absent} found nobody, "
                + $"{reads.HandedOn} of a number that was handed on and never free; at most {reads.MostOffers} offers.");
            absent += reads.Absent;
            handedOn += reads.HandedOn;
        }

        Assert.True(absent > 0 && handedOn > 0, "The steps did not meet the reads.");
    }
}
