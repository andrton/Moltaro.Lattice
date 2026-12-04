using System.Globalization;
using System.Text.Json;
using Moltaro.Lattice.Measurements.Node.Driver;
using Moltaro.Lattice.Measurements.Node.Reports;

namespace Moltaro.Lattice.Engine.Tests.Gate.Node;

// No figure is left readable before it is released: the report a node writes is deleted as soon as the
// driver has taken it, whether it read or not, and when its node failed after writing it, unless the
// figures of a gate run were released. The folder of an invocation is named by its kind. A file in the
// temporary folder stands for the report; nothing runs.
public sealed class NodeReportFileTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"node-report-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(_path);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_report_taken_is_read_and_deleted_unless_it_is_kept(bool keep)
    {
        NodeJson.Write(_path, new ReportOfTest(7));

        var report = NodeJson.Take<ReportOfTest>(_path, keep);

        Assert.Equal(7, report.Value);
        Assert.Equal(keep, File.Exists(_path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_report_that_does_not_read_fails_and_is_deleted_unless_it_is_kept(bool keep)
    {
        File.WriteAllText(_path, "{ \"Value\": ");

        Assert.ThrowsAny<JsonException>(() => NodeJson.Take<ReportOfTest>(_path, keep));
        Assert.Equal(keep, File.Exists(_path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_report_of_a_node_that_failed_is_dropped_unless_it_is_kept(bool keep)
    {
        NodeJson.Write(_path, new ReportOfTest(7));

        NodeJson.Drop(_path, keep);

        Assert.Equal(keep, File.Exists(_path));
    }

    [Fact]
    public void Dropping_a_report_that_was_never_written_is_no_failure()
    {
        NodeJson.Drop(_path, keep: false);

        Assert.False(File.Exists(_path));
    }

    [Theory]
    [InlineData(nameof(NodeRunKindEnum.Gate), false, false)]
    [InlineData(nameof(NodeRunKindEnum.Gate), true, true)]
    [InlineData(nameof(NodeRunKindEnum.Smoke), false, false)]
    [InlineData(nameof(NodeRunKindEnum.Smoke), true, false)]
    public void Only_a_gate_run_with_released_figures_keeps_the_reports_of_its_nodes(string kind, bool releaseFigures, bool kept)
    {
        Assert.Equal(kept, NodeDriver.KeepsReports(Enum.Parse<NodeRunKindEnum>(kind), releaseFigures));
    }

    [Theory]
    [InlineData(nameof(NodeRunKindEnum.Gate), "gate-20261204-101112")]
    [InlineData(nameof(NodeRunKindEnum.Smoke), "smoke-20261204-101112")]
    public void The_folder_of_an_invocation_is_named_by_its_kind_and_its_time(string kind, string folder)
    {
        var started = DateTimeOffset.Parse("2026-12-04T10:11:12Z", CultureInfo.InvariantCulture);

        Assert.Equal(folder, NodeDriver.FolderName(Enum.Parse<NodeRunKindEnum>(kind), started));
    }

    public sealed record ReportOfTest(int Value);
}
