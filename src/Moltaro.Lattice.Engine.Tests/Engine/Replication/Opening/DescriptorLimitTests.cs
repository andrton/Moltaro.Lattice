using Moltaro.Lattice.Engine.Children;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// How many descriptors a process may have open, as Linux tells it (docs/design/milestone-1-engine-contract.md, "The
// listener of a master"). Without a limit that can be read a master has no bound, and nothing fails.
public sealed class DescriptorLimitTests
{
    private const string Head = "Limit                     Soft Limit           Hard Limit           Units     \n" +
        "Max processes             127653               127654               processes \n";

    private const string Tail = "Max locked memory         8388608              8388608              bytes     \n";

    [Theory]
    [InlineData("Max open files            1024                 524288               files     \n", 1024L)]
    [InlineData("Max open files            unlimited            unlimited            files     \n", null)]
    [InlineData("", null)]
    public void The_limit_is_the_soft_limit_of_open_files_and_none_when_it_is_unlimited_or_not_named(string line, long? limit) =>
        Assert.Equal(limit, DescriptorLimit.Parse(Head + line + Tail));

    [Fact]
    public void A_file_that_does_not_exist_gives_no_limit() =>
        Assert.Null(DescriptorLimit.Read(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))));

    // The system refuses to open a directory as a file, with the exception of a file that may not be read.
    [Fact]
    public void A_file_that_refuses_access_gives_no_limit()
    {
        var refusing = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(refusing));
        Assert.Null(DescriptorLimit.Read(refusing));
    }
}
