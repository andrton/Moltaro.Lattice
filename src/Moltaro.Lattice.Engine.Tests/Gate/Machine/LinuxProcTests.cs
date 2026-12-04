using Moltaro.Lattice.Measurements.Host;

namespace Moltaro.Lattice.Engine.Tests.Gate.Machine;

// On a Linux host the check of the machine reads its free memory from MemAvailable of /proc/meminfo, in
// kB, and the utilization of its processors from the line "cpu" of /proc/stat, whose fields user, nice,
// system, idle, iowait, irq, softirq and steal make the total, with iowait counted as idle and guest and
// guest_nice not added again, since the kernel counts them in user and nice. The texts are fixed samples
// of those files.
public sealed class LinuxProcTests
{
    private const string Meminfo =
        "MemTotal:       65701640 kB\n" +
        "MemFree:        61234560 kB\n" +
        "MemAvailable:   64159744 kB\n" +
        "Buffers:          123456 kB\n" +
        "Cached:          2345678 kB\n";

    private const string Stat =
        "cpu  10132153 290696 3084719 46828483 16683 0 25195 0 175628 0\n" +
        "cpu0 1393280 32966 572056 13343292 6080 0 17875 0 0 0\n" +
        "intr 199292345 0 0 0\n";

    [Fact]
    public void MemAvailable_is_read_in_bytes_from_the_kilobytes_of_proc_meminfo()
    {
        Assert.Equal(64_159_744L * 1024, LinuxProc.MemAvailableBytes(Meminfo));
    }

    [Fact]
    public void A_meminfo_without_MemAvailable_is_an_error_not_an_empty_reading()
    {
        Assert.Throws<InvalidOperationException>(() => LinuxProc.MemAvailableBytes("MemTotal:       65701640 kB\nMemFree:        61234560 kB\n"));
    }

    [Fact]
    public void The_processor_times_are_the_cpu_line_of_proc_stat_with_iowait_as_idle_and_guest_not_added_again()
    {
        var times = LinuxProc.ProcessorTimes(Stat);

        Assert.Equal(46_828_483UL + 16_683UL, times.Idle);
        Assert.Equal(10_132_153UL + 290_696UL + 3_084_719UL + 46_828_483UL + 16_683UL + 0UL + 25_195UL + 0UL, times.Total);
    }

    [Theory]
    [InlineData("cpu0 1393280 32966 572056 13343292 6080 0 17875 0 0 0\n")]
    [InlineData("cpu  10132153 290696 3084719 46828483\n")]
    [InlineData("")]
    public void A_stat_text_that_does_not_begin_with_the_times_of_the_whole_machine_is_an_error(string stat)
    {
        Assert.Throws<InvalidOperationException>(() => LinuxProc.ProcessorTimes(stat));
    }
}
