using System.Globalization;

namespace Moltaro.Lattice.Tests.Database.Breaker;

// Probes against the text an application stores and sends (LatticePosition.TryParse): every position goes
// there and back, and a text that lost its end is no position, since a wait for an earlier one succeeds too soon.
public sealed class PositionTextProbes(ITestOutputHelper output)
{
    [Fact]
    public void Any_position_goes_through_its_text_and_back_under_any_culture()
    {
        var seed = Environment.TickCount;
        output.WriteLine($"Seed {seed}");
        var random = new Random(seed);
        var cultures = new[] { "", "tr-TR", "ar-SA", "fa-IR", "sv-SE" };
        for (var round = 0; round < 10_000; round++)
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultures[round % cultures.Length]);
            var history = Any(random) | 1;
            var leadership = Any(random) >> 1;
            var sequence = Any(random);
            var text = string.Create(CultureInfo.InvariantCulture, $"{history:x16}-{leadership:x16}-{sequence:x16}");

            Assert.True(LatticePosition.TryParse(text, out var position), text);
            Assert.Equal(text, position.ToString());
            Assert.Equal(position, LatticePosition.Parse(position.ToString()));
        }
    }

    // As a header, a cookie or a column of a fixed length cuts it.
    [Fact]
    public void A_text_cut_short_is_not_read_as_an_earlier_position()
    {
        const string text = "0123456789abcdef-000000070000000a-00000000000001f4";
        Assert.True(LatticePosition.TryParse(text, out _));
        var read = Enumerable.Range(0, text.Length).Select(length => text[..length]).Where(cut => LatticePosition.TryParse(cut, out _)).ToArray();

        Assert.True(read.Length == 0, $"These cuts of \"{text}\" were read as positions: {string.Join(", ", read)}");
    }

    // A value of any number of digits.
    private static ulong Any(Random random) => (ulong)random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64);
}
