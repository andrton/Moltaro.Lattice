namespace Moltaro.Lattice.Tests.Database;

// The text of a position in its three parts, the history, the leadership and the sequence. The documentation leaves the
// form undescribed, so these tests, which no database needs, are the one place of the suite that writes such texts to
// check them (docs/decisions/session-consistency.md, "Meaning of a position").
public sealed class PositionTextTests
{
    private const string History = "0123456789abcdef";

    // The leadership and the sequence at both ends of their ranges, and a leadership with both halves in use.
    [Theory]
    [InlineData("0-0")]
    [InlineData("70000000a-1f")]
    [InlineData("7fffffffffffffff-ffffffffffffffff")]
    public void Text_of_a_position_goes_there_and_back_with_every_part(string rest)
    {
        var text = $"{History}-{rest}";

        Assert.Equal(text, LatticePosition.Parse(text).ToString());
    }

    [Fact]
    public void Positions_that_differ_only_in_their_leadership_are_different_positions()
    {
        var lost = LatticePosition.Parse($"{History}-500000001-78");
        var written = LatticePosition.Parse($"{History}-600000001-78");

        Assert.NotEqual(lost, written);
        Assert.True(lost != written);
        Assert.Equal(lost, LatticePosition.Parse(lost.ToString()));
    }

    // Two parts, the form before the leadership was a part of it; a part too many; a part left out; a leadership above the
    // largest number.
    [Theory]
    [InlineData("78")]
    [InlineData("500000001-78-1")]
    [InlineData("-78")]
    [InlineData("500000001-")]
    [InlineData("8000000000000000-78")]
    public void Text_without_exactly_a_history_a_leadership_and_a_sequence_is_refused(string rest)
    {
        Assert.False(LatticePosition.TryParse($"{History}-{rest}", out var position));
        Assert.False(position.IsValid);
    }
}
