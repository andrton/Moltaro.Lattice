namespace Moltaro.Lattice.Tests.Database;

// The text of a position in its three parts, the history, the leadership and the sequence, 16 digits each. The
// documentation describes only its length, which an application needs to store it, so these tests, which no database needs,
// are the one place of the suite that writes such texts to check them (docs/decisions/session-consistency.md, "Meaning of a
// position").
public sealed class PositionTextTests
{
    private const string History = "0123456789abcdef";

    // The leadership and the sequence at both ends of their ranges, and a leadership with both halves in use.
    [Theory]
    [InlineData("0000000000000000-0000000000000000")]
    [InlineData("000000070000000a-000000000000001f")]
    [InlineData("7fffffffffffffff-ffffffffffffffff")]
    public void Text_of_a_position_goes_there_and_back_with_every_part(string rest)
    {
        var text = $"{History}-{rest}";

        Assert.Equal(50, text.Length);
        Assert.Equal(text, LatticePosition.Parse(text).ToString());
    }

    [Fact]
    public void Positions_that_differ_only_in_their_leadership_are_different_positions()
    {
        var lost = LatticePosition.Parse($"{History}-0000000500000001-0000000000000078");
        var written = LatticePosition.Parse($"{History}-0000000600000001-0000000000000078");

        Assert.NotEqual(lost, written);
        Assert.True(lost != written);
        Assert.Equal(lost, LatticePosition.Parse(lost.ToString()));
    }

    // Two parts, the form before the leadership was a part of it; a part too many; a part left out; a leadership above the
    // largest number; the parts without their zeros; a column of a fixed length that lost the last digit and fills up with
    // a space.
    [Theory]
    [InlineData("0000000000000078")]
    [InlineData("0000000500000001-0000000000000078-0000000000000001")]
    [InlineData("-0000000000000078")]
    [InlineData("0000000500000001-")]
    [InlineData("8000000000000000-0000000000000078")]
    [InlineData("500000001-78")]
    [InlineData("0000000500000001-000000000000007 ")]
    public void Text_without_exactly_a_history_a_leadership_and_a_sequence_is_refused(string rest)
    {
        Assert.False(LatticePosition.TryParse($"{History}-{rest}", out var position));
        Assert.False(position.IsValid);
    }
}
