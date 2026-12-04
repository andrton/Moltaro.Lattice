using Moltaro.Lattice.Measurements.Machine;

namespace Moltaro.Lattice.Engine.Tests.Gate.Machine;

// The check of the machine before a gate run (docs/design/performance-requirements.md, "Accepted
// measurement conditions"): it refuses when free memory, of the host or of the virtual machine of the
// containers, does not cover the sum of the limits with the margin, when the processor was not quiet for
// the whole window, and when a container this run did not start is running; it admits a quiet machine.
// The decision is a function of readings and thresholds, so the readings are given here, with thresholds
// unlike those of the committed manifest, so that a check that ignored its thresholds would fail.
public sealed class MachineCheckTests
{
    private const long GiB = 1L << 30;

    // The memory limits of the containers of the run.
    private const long Limits = 5 * GiB;

    // The number of samples the window holds.
    private const int Samples = 40;

    // A margin of 3 GiB, a window of 40 samples half a second apart, each under 25% of the machine.
    private static readonly MachineThresholds Thresholds = new(3 * GiB, TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(500), 0.25);

    [Fact]
    public void A_quiet_machine_with_enough_free_memory_and_no_foreign_container_is_admitted()
    {
        var verdict = MachineCheck.Decide(Quiet(), Thresholds, Limits);

        Assert.True(verdict.Admitted);
        Assert.Empty(verdict.Refusals);
    }

    [Fact]
    public void Free_memory_that_exactly_covers_the_limits_and_the_margin_is_enough()
    {
        var readings = Quiet() with { HostAvailableBytes = Limits + Thresholds.MemoryMarginBytes, VirtualMachineAvailableBytes = Limits + Thresholds.MemoryMarginBytes };

        Assert.True(MachineCheck.Decide(readings, Thresholds, Limits).Admitted);
    }

    [Fact]
    public void Too_little_free_memory_on_the_host_is_refused()
    {
        var readings = Quiet() with { HostAvailableBytes = Limits + Thresholds.MemoryMarginBytes - 1 };

        AssertRefused(MachineCheck.Decide(readings, Thresholds, Limits), MachineRefusalEnum.HostMemory);
    }

    [Fact]
    public void Too_little_free_memory_in_the_virtual_machine_of_the_containers_is_refused()
    {
        var readings = Quiet() with { VirtualMachineAvailableBytes = Limits + Thresholds.MemoryMarginBytes - 1 };

        AssertRefused(MachineCheck.Decide(readings, Thresholds, Limits), MachineRefusalEnum.VirtualMachineMemory);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    [InlineData(Samples - 1)]
    public void One_sample_at_the_threshold_anywhere_in_the_window_is_refused(int position)
    {
        var samples = Enumerable.Repeat(0.03, Samples).ToArray();
        samples[position] = 0.25;

        AssertRefused(MachineCheck.Decide(Quiet() with { ProcessorUtilization = samples }, Thresholds, Limits), MachineRefusalEnum.Processor);
    }

    [Fact]
    public void Every_sample_just_under_the_threshold_is_admitted()
    {
        var readings = Quiet() with { ProcessorUtilization = Enumerable.Repeat(0.2499, Samples).ToArray() };

        Assert.True(MachineCheck.Decide(readings, Thresholds, Limits).Admitted);
    }

    [Fact]
    public void Samples_that_do_not_cover_the_quiet_window_are_refused()
    {
        var readings = Quiet() with { ProcessorUtilization = Enumerable.Repeat(0.03, Samples - 1).ToArray() };

        AssertRefused(MachineCheck.Decide(readings, Thresholds, Limits), MachineRefusalEnum.Processor);
    }

    [Fact]
    public void A_running_container_that_the_run_did_not_start_is_refused()
    {
        var readings = Quiet() with { ForeignContainers = ["postgres-left-running"] };

        var verdict = MachineCheck.Decide(readings, Thresholds, Limits);

        AssertRefused(verdict, MachineRefusalEnum.ForeignContainer);
        Assert.Contains("postgres-left-running", verdict.Refusals.Single().Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_reason_to_refuse_is_reported_not_only_the_first()
    {
        var readings = new MachineReadings(6 * GiB, 6 * GiB, [0.9], ["other"]);

        var kinds = MachineCheck.Decide(readings, Thresholds, Limits).Refusals.Select(refusal => refusal.Kind).Order();

        Assert.Equal(Enum.GetValues<MachineRefusalEnum>().Order(), kinds);
    }

    [Fact]
    public void No_sample_of_the_processor_is_refused_even_when_the_window_holds_no_interval()
    {
        var window = Thresholds with { QuietWindow = TimeSpan.FromMilliseconds(400) };
        var readings = Quiet() with { ProcessorUtilization = [] };

        AssertRefused(MachineCheck.Decide(readings, window, Limits), MachineRefusalEnum.Processor);
    }

    // Plenty of free memory, a processor at 3% in every sample of the window, no other container.
    private static MachineReadings Quiet() => new(16 * GiB, 16 * GiB, Enumerable.Repeat(0.03, Samples).ToArray(), []);

    private static void AssertRefused(MachineVerdict verdict, MachineRefusalEnum kind)
    {
        Assert.False(verdict.Admitted);

        var refusal = Assert.Single(verdict.Refusals);
        Assert.Equal(kind, refusal.Kind);
        Assert.False(string.IsNullOrWhiteSpace(refusal.Reason));
    }
}
