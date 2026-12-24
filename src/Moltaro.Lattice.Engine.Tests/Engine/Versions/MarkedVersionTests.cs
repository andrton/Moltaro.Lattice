namespace Moltaro.Lattice.Engine.Tests.Engine.Versions;

// The Int64 version and the revision as they are made of what numbers a state (RevisionParts): its history, its sequence
// and its mark, the number of its batch member with the random half of its leadership.
public sealed class MarkedVersionTests
{
    // 0 says that an entity was never stored (LatticeEntityType.Version). The histories are the ends of their range and
    // one in between.
    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(0xFFFFu)]
    [InlineData(0x1_0000u)]
    [InlineData(0xFFFF_FFFFu)]
    public void No_mark_gives_an_Int64_version_of_0_at_either_end_of_the_sequences(uint mark)
    {
        foreach (var history in new[] { 1ul, 0x0123_4567_89AB_CDEFul, ulong.MaxValue })
        {
            Assert.NotEqual(0, new RevisionParts(history, 1, mark).Int64Version);
            Assert.NotEqual(0, new RevisionParts(history, (1ul << 48) - 1, mark).Int64Version);
        }
    }

    // A MemoryOnly master has the leadership 0, so its marks are the numbers of its members: every value it gave before
    // the mark had a leadership stays as it is.
    [Fact]
    public void A_mark_below_65_536_gives_the_revision_and_the_version_of_a_number_without_a_leadership()
    {
        var single = new RevisionParts(0x0123_4567_89AB_CDEF, 5, 0);
        var member = new RevisionParts(0x0123_4567_89AB_CDEF, 5, 0xFFFF);

        Assert.Equal("0123456789abcdef0000000000000005", single.Revision.ToString());
        Assert.Equal("0123ba9889abcdef0000000000000005", member.Revision.ToString());
        Assert.Equal(-6_415_770_556_708_206_613, single.Int64Version);
        Assert.Equal(4_047_442_916_265_031_748, member.Int64Version);
    }
}
