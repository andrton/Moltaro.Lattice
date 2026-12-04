using Moltaro.Lattice.Measurements.Manifests;
using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Engine.Tests.Gate.Node;

// A node writes what it observed of its container and stops when the control group it runs in does not
// hold the limits the driver gave it: a run under other limits would measure another machine. cgroup v2
// writes memory.max in bytes, memory.swap.max as the swap beyond the memory, which is none when the swap
// limit equals the memory limit, and cpu.max as the quota over the period, which docker sets to 100,000
// microseconds. Synthetic values; nothing is read from a container here.
public sealed class ObservedConditionsTests
{
    private static readonly ContainerLimits Limits = new(8, 2L << 30);

    [Fact]
    public void Values_of_the_control_group_that_are_the_limits_agree()
    {
        Assert.Null(Observed("2147483648", "0", "800000 100000").Disagreement(Limits));
    }

    [Theory]
    [InlineData("1073741824", "0", "800000 100000")]
    [InlineData("max", "0", "800000 100000")]
    [InlineData("2147483648", "max", "800000 100000")]
    [InlineData("2147483648", "0", "400000 100000")]
    [InlineData("2147483648", "0", "max 100000")]
    [InlineData(null, null, null)]
    public void Values_of_the_control_group_that_differ_from_the_limits_are_named(string? memory, string? swap, string? cpu)
    {
        Assert.False(string.IsNullOrWhiteSpace(Observed(memory, swap, cpu).Disagreement(Limits)));
    }

    private static ObservedConditions Observed(string? memory, string? swap, string? cpu) =>
        new("memory-1-engine", ".NET", "Linux", 8, memory, swap, cpu, "digest");
}
