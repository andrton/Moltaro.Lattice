using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Engine.Tests.Gate.Report;

// The report of the single-node runs prints no measured figure until the figures are released, after the
// managed reference was reviewed as an honest baseline: it writes "withheld" in place of every figure.
// Released, it prints every figure: the totals of the sides, the latencies, the counts and the scaling.
// Synthetic results (SyntheticResults); nothing is measured here.
public sealed class GateReportTests
{
    [Fact(Skip = GateHarness.NotBuilt)]
    public void Without_release_the_report_prints_withheld_and_no_figure()
    {
        var report = string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures: false));

        Assert.Contains("withheld", report, StringComparison.Ordinal);
        Assert.All(SyntheticResults.Printed, figure => Assert.DoesNotContain(figure, report, StringComparison.Ordinal));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void Released_the_report_prints_every_figure_with_the_image_and_the_manifest()
    {
        var report = string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures: true));

        Assert.All(SyntheticResults.Printed, figure => Assert.Contains(figure, report, StringComparison.Ordinal));
        Assert.Contains("lattice-node:test", report, StringComparison.Ordinal);
        Assert.Contains("single-node", report, StringComparison.Ordinal);
        Assert.DoesNotContain("withheld", report, StringComparison.Ordinal);
    }
}
