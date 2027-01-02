using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Tests.Indexes.BeginsWith.Probes;

// Random searches, conditions and counts by the beginning of a text, and by every key that is none, over texts made of letters
// that are hard to compare. The judge looks at the letters and never asks a comparison of Lattice. LATTICE_PROBE_ROUNDS and
// LATTICE_PROBE_FIRST_SEED give a long run or another one.
public sealed class BeginningsProbes(ITestOutputHelper output)
{
    private static readonly int Rounds = LongRun.Number("LATTICE_PROBE_ROUNDS", 6);

    private static readonly int Seed = LongRun.Number("LATTICE_PROBE_FIRST_SEED", 1);

    [Theory]
    [InlineData("Utf8")]
    [InlineData("Utf16")]
    public async Task Every_key_finds_what_a_look_at_the_letters_of_every_text_finds(string encoding)
    {
        var (asked, matched) = (0, 0);

        for (var seed = Seed; seed < Seed + Rounds; seed++)
        {
            var round = new PageRound(encoding, seed);
            await round.RunAsync();
            (asked, matched) = (asked + round.Asked, matched + round.Matched);
        }

        output.WriteLine($"{encoding}, seeds {Seed} to {Seed + Rounds - 1}: {asked} questions, of which {matched} found something.");
        Assert.True(matched > asked / 4, "Too few questions found something to say much.");
    }
}
