using System.Globalization;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.SmallLeaves;

// A read by the full key of a unique index stops at each of its steps, and at each the publications of its node go on by what
// a seed draws: they hand the value on, free it, split, merge and empty the leaves about it, and stand between their own
// steps (SteppedRead). Its answer is what was so at a position during it, and it ends once nothing is written any more.
// LATTICE_STEP_SEEDS and LATTICE_STEP_FIRST_SEED size a long run.
public sealed class ReadBetweenPublicationsTests(ITestOutputHelper output)
{
    private const int ReadsOfASeed = 150;

    // A rule that is too weak answers falsely long before this seed.
    private const int MostSeedsOfAWeakRule = 40;

    private static readonly int Seeds = LongRun.Number("LATTICE_STEP_SEEDS", 2);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_STEP_FIRST_SEED", 1);

    public static TheoryData<string> Nodes => [.. LeafNodes.Names];

    public static TheoryData<string> WeakRules => [nameof(LookRuleEnum.StampsAlone), nameof(LookRuleEnum.LeafAlone), nameof(LookRuleEnum.RootsAlone)];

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
                var form = BerthRead.Forms[number % BerthRead.Forms.Length];
                var failure = await reads.ReadAsync(number, focus => BerthRead.Of(reads.Reader, form, focus));

                Assert.True(failure is null, $"{form}: {failure}");
            }

            output.WriteLine($"The {node}, seed {seed}: {ReadsOfASeed} reads, {reads.Absent} found nobody, {reads.HandedOn} of a number that was handed on and never free; at most {reads.MostOffers} offers.");
            absent += reads.Absent;
            handedOn += reads.HandedOn;
        }

        Assert.True(absent > 0 && handedOn > 0, "The steps did not meet the reads.");
    }

    // The rule of the engine written again answers as the engine does, and each of its three grounds is used.
    [Fact]
    public async Task Copy_of_the_rule_of_the_engine_answers_what_was_so_in_the_same_steps()
    {
        var (overOneLeaf, atTheSamePosition, withTheSameFirstLeaf) = (0, 0, 0);

        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            await using var reads = await SteppedRead.OpenAsync("master", seed, ReadsOfASeed);
            var look = new CopiedLook(reads, LookRuleEnum.AsTheEngine);

            for (var number = 0; number < ReadsOfASeed; number++)
            {
                Assert.Null(await reads.ReadAsync(number, look.Find));
            }

            output.WriteLine($"Seed {seed}: absent over one leaf {look.OverOneLeaf}, at the same position {look.AtTheSamePosition}, with the same first leaf {look.WithTheSameFirstLeaf}; "
                + $"{look.Repeated} looks were repeated, {look.OverMoreLeaves} of them after more than two leaves.");
            overOneLeaf += look.OverOneLeaf;
            atTheSamePosition += look.AtTheSamePosition;
            withTheSameFirstLeaf += look.WithTheSameFirstLeaf;
        }

        Assert.True(overOneLeaf > 0 && atTheSamePosition > 0 && withTheSameFirstLeaf > 0, "A ground for an absence was not met.");
    }

    // What shows that the steps meet the courses for which the rule of the engine asks both for the leaf and for its roots.
    [Theory]
    [MemberData(nameof(WeakRules))]
    public async Task Weaker_rule_answers_falsely_in_some_of_the_same_steps(string rule)
    {
        for (var seed = 1; seed <= MostSeedsOfAWeakRule; seed++)
        {
            await using var reads = await SteppedRead.OpenAsync("master", seed, ReadsOfASeed);
            var look = new CopiedLook(reads, Enum.Parse<LookRuleEnum>(rule));

            for (var number = 0; number < ReadsOfASeed; number++)
            {
                if (await reads.ReadAsync(number, look.Find) is { } failure)
                {
                    output.WriteLine($"{rule}, after {(((seed - 1) * ReadsOfASeed) + number + 1).ToString(CultureInfo.InvariantCulture)} reads. {failure}");
                    return;
                }
            }
        }

        Assert.Fail($"The rule {rule} answered every read rightly.");
    }
}
