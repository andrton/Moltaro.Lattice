using Moltaro.Lattice.Measurements.Node.Runs;
using Moltaro.Lattice.Measurements.Sides;

namespace Moltaro.Lattice.Engine.Tests.Gate.Node;

// A figure is never taken under other limits than the manifest's: a node whose control group does not
// hold the limits it was given exits with NodeProgram.OtherLimits before it runs or writes anything. The
// limits given here are odd ones that no control group holds: on Windows the node sees no control group
// at all, and on Linux none is set to them. No container runs.
public sealed class NodeLimitsTests
{
    [Fact]
    public async Task A_node_that_does_not_find_its_limits_in_its_control_group_exits_with_3_without_writing_its_report()
    {
        var report = $"limits-{Guid.NewGuid():N}.json";

        var exit = await NodeProgram.RunAsync(["memory", "1.25", "123456789", EngineSide.SideName, "2", report]);

        Assert.Equal(NodeProgram.OtherLimits, exit);
        Assert.Equal(3, exit);
        Assert.False(File.Exists(Path.Combine(NodeProgram.ReportMount, report)));
    }
}
