using Moltaro.Lattice.Measurements.Node.Driver;

namespace Moltaro.Lattice.Engine.Tests.Gate.Node;

// A smoke run shows that the image builds and every side runs; it prints no figure, only "withheld", even
// when the figures were released. Only a gate run prints them, and only released. Synthetic results
// (SyntheticResults); nothing is measured here.
public sealed class NodeReportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_smoke_run_prints_no_figure_of_the_gates(bool releaseFigures)
    {
        var report = string.Join(Environment.NewLine, NodeDriver.Report(SyntheticResults.Of(), NodeRunKindEnum.Smoke, releaseFigures));

        Assert.Contains("withheld", report, StringComparison.Ordinal);
        Assert.All(SyntheticResults.Printed, figure => Assert.DoesNotContain(figure, report, StringComparison.Ordinal));
    }

    [Fact]
    public void A_gate_run_prints_its_figures_only_when_they_were_released()
    {
        var withheld = string.Join(Environment.NewLine, NodeDriver.Report(SyntheticResults.Of(), NodeRunKindEnum.Gate, releaseFigures: false));
        var released = string.Join(Environment.NewLine, NodeDriver.Report(SyntheticResults.Of(), NodeRunKindEnum.Gate, releaseFigures: true));

        Assert.All(SyntheticResults.Printed, figure => Assert.DoesNotContain(figure, withheld, StringComparison.Ordinal));
        Assert.All(SyntheticResults.Printed, figure => Assert.Contains(figure, released, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(nameof(NodeRunKindEnum.Gate))]
    [InlineData(nameof(NodeRunKindEnum.Smoke))]
    public void The_report_begins_with_the_kind_of_its_run(string kind)
    {
        var report = NodeDriver.Report(SyntheticResults.Of(), Enum.Parse<NodeRunKindEnum>(kind), releaseFigures: false);

        Assert.Contains(kind, report[0], StringComparison.Ordinal);
    }
}
