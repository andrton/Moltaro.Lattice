using System.Globalization;

namespace Moltaro.Lattice.Tests.Database.Breaker;

// A probe against the text an application stores and sends (LatticePosition.TryParse): every position goes there and back.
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
            var text = string.Create(CultureInfo.InvariantCulture, $"{history:x16}-{leadership:x}-{sequence:x}");

            Assert.True(LatticePosition.TryParse(text, out var position), text);
            Assert.Equal(text, position.ToString());
            Assert.Equal(position, LatticePosition.Parse(position.ToString()));
        }
    }

    // A value of any number of digits.
    private static ulong Any(Random random) => (ulong)random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64);
}
