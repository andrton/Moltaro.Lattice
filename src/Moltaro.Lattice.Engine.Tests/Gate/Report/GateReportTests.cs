using Moltaro.Lattice.Measurements;
using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Engine.Tests.Gate.Report;

// The report of the single-node runs prints no measured figure until the figures are released, after the
// managed reference was reviewed as an honest baseline: it writes "withheld" in place of every figure.
// Released, it prints every figure: the totals of the sides, the latencies, the counts and the scaling.
// Synthetic results (SyntheticResults); nothing is measured here.
public sealed class GateReportTests
{
    [Fact]
    public void Without_release_the_report_prints_withheld_and_no_figure()
    {
        var report = string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures: false));

        Assert.Contains("withheld", report, StringComparison.Ordinal);
        Assert.All(SyntheticResults.Printed, figure => Assert.DoesNotContain(figure, report, StringComparison.Ordinal));
    }

    [Fact]
    public void Released_the_report_prints_every_figure_with_the_image_and_the_manifest()
    {
        var report = string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures: true));

        Assert.All(SyntheticResults.Printed, figure => Assert.Contains(figure, report, StringComparison.Ordinal));
        Assert.Contains("lattice-node:test", report, StringComparison.Ordinal);
        Assert.Contains("single-node", report, StringComparison.Ordinal);
        Assert.DoesNotContain("withheld", report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_report_states_the_host_and_its_Docker_engine_whether_or_not_the_figures_are_released(bool releaseFigures)
    {
        var report = string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures));

        Assert.Contains(SyntheticResults.Host, report, StringComparison.Ordinal);
    }

    [Fact]
    public void Released_every_latency_run_is_printed_and_the_early_figure_is_the_run_with_the_largest_p99()
    {
        var report = Released();

        Assert.Contains("3210.9", report, StringComparison.Ordinal);
        Assert.Contains("4321.7", report, StringComparison.Ordinal);
        Assert.Contains("early figure: run 2, the largest p99 of 2 runs", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Released_the_counts_of_every_run_are_summed_with_the_admitted_and_the_largest_maximum_is_printed()
    {
        var report = Released();

        Assert.Contains("offered 15555554, admitted 15555552, completed 15555550, refused 2, uncertain 2", report, StringComparison.Ordinal);
        Assert.Contains("the largest maximum 12345.6", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Released_reads_by_identifier_and_by_exact_index_are_printed_on_lines_of_their_own()
    {
        var report = Released();

        Assert.Contains(nameof(LatencyClassEnum.IdentifierReads), report, StringComparison.Ordinal);
        Assert.Contains(nameof(LatencyClassEnum.ExactIndexReads), report, StringComparison.Ordinal);
        Assert.Contains("2468.1", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Released_the_scaling_shows_the_smallest_and_the_largest_round_of_each_number_of_threads()
    {
        Assert.Contains("4 threads: smallest 91234.5 in round 2, largest 98765.4 in round 1", Released(), StringComparison.Ordinal);
    }

    [Fact]
    public void Released_the_ratios_compare_the_largest_total_of_the_engine_with_the_smallest_of_each_variant()
    {
        var report = Released();

        Assert.Contains("the engine's largest", report, StringComparison.Ordinal);
        Assert.Contains("against the variant's smallest", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_release_no_figure_of_any_run_or_round_is_printed()
    {
        var report = string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures: false));

        Assert.All(["3210.9", "12345.6", "15555554", "2468.1", "91234.5"], figure => Assert.DoesNotContain(figure, report, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void With_or_without_release_the_report_states_the_observed_conditions_the_overhead_of_the_harness_what_the_reference_omits_and_the_whole_manifest(bool releaseFigures)
    {
        var report = string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures));

        Assert.Contains(SyntheticResults.ObservedRuntime, report, StringComparison.Ordinal);
        Assert.Contains("memory.max 2147483648", report, StringComparison.Ordinal);
        Assert.Contains("cpu.max 800000 100000", report, StringComparison.Ordinal);
        Assert.Contains("13.7", report, StringComparison.Ordinal);
        Assert.Contains(SyntheticResults.ManifestText, report, StringComparison.Ordinal);
        Assert.Contains("keeps no revision per entity", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Released_each_latency_is_said_to_include_the_lateness_of_its_wake_up_shown_under_the_lines_of_its_run()
    {
        var lines = GateReport.Render(SyntheticResults.Of(), releaseFigures: true).ToList();
        var firstRun = lines.FindIndex(line => line.Contains("3210.9", StringComparison.Ordinal));
        var firstLateness = lines.FindIndex(line => line.Contains("13.7", StringComparison.Ordinal));
        var secondRun = lines.FindIndex(line => line.Contains("4321.7", StringComparison.Ordinal));

        Assert.Contains(lines, line => line.Contains("includes the lateness of the wake-up", StringComparison.Ordinal));
        Assert.True(firstRun < firstLateness && firstLateness < secondRun, "The lateness of run 1 is printed under the lines of run 1, before those of run 2.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_overhead_says_that_the_lateness_holds_pauses_of_the_runtime_and_the_scheduling_of_the_container(bool releaseFigures)
    {
        var report = string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures));

        Assert.Contains("pauses of the runtime", report, StringComparison.Ordinal);
        Assert.Contains("scheduling of the container", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_release_the_overhead_prints_neither_the_count_of_wake_ups_nor_the_largest_lateness()
    {
        var withheld = string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures: false));
        var released = Released();

        // 1,000,000 wake-ups, the largest 432.1 microseconds late.
        Assert.DoesNotContain("1000000", withheld, StringComparison.Ordinal);
        Assert.DoesNotContain("432.1", withheld, StringComparison.Ordinal);
        Assert.Contains("1000000", released, StringComparison.Ordinal);
        Assert.Contains("432.1", released, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_report_prints_the_expected_digest_of_the_fixture_beside_the_digest_of_each_node(bool releaseFigures)
    {
        var report = string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures));

        Assert.Contains(ReferenceFixture.ExpectedDigest, report, StringComparison.Ordinal);
    }

    private static string Released() => string.Join(Environment.NewLine, GateReport.Render(SyntheticResults.Of(), releaseFigures: true));
}
