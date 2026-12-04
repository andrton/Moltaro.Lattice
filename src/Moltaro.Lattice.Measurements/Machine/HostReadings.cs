using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Measurements.Host;

namespace Moltaro.Lattice.Measurements.Machine;

// The readings of the check of the machine, taken on the Windows host before a gate run: the free memory
// of the host from GlobalMemoryStatusEx, the utilization of its processors from GetSystemTimes, one sample
// each interval over the quiet window, the memory available in the virtual machine of the containers from
// MemAvailable of /proc/meminfo, read in a throwaway container of the node's image, and the running
// containers from docker ps. No container of the runs runs while the readings are taken, so every running
// container is foreign.
internal static class HostReadings
{
    public static async Task<MachineReadings> ReadAsync(MachineThresholds thresholds, string image, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The check of the machine reads a Windows host.");
        }

        var foreign = (await HostCommands.RunAsync("docker", ["ps", "--format", "{{.Names}}"], cancellationToken))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var meminfo = await HostCommands.RunAsync("docker", ["run", "--rm", "--pull", "never", "--entrypoint", "cat", image, "/proc/meminfo"], cancellationToken);
        var samples = await ProcessorAsync(thresholds, cancellationToken);

        return new MachineReadings(HostAvailable(), MemAvailable(meminfo), samples, foreign);
    }

    // The bytes of MemAvailable, which /proc/meminfo states in kB.
    private static long MemAvailable(string meminfo)
    {
        foreach (var line in meminfo.Split('\n'))
        {
            if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
            {
                var kilobytes = line["MemAvailable:".Length..].Replace("kB", "", StringComparison.Ordinal).Trim();

                return long.Parse(kilobytes, CultureInfo.InvariantCulture) * 1024;
            }
        }

        throw new InvalidOperationException("The virtual machine states no MemAvailable.");
    }

    private static long HostAvailable()
    {
        return (long)WindowsMemoryStatus.Read().AvailablePhysical;
    }

    // The utilization of the whole machine in each interval of the window, from 0 to 1, oldest first.
    private static async Task<List<double>> ProcessorAsync(MachineThresholds thresholds, CancellationToken cancellationToken)
    {
        var count = (int)(thresholds.QuietWindow.Ticks / thresholds.SampleInterval.Ticks);
        var samples = new List<double>(count);
        var (idle, kernel, user) = Times();
        var clock = Stopwatch.StartNew();

        for (var sample = 1; sample <= count; sample++)
        {
            var due = thresholds.SampleInterval * sample - clock.Elapsed;

            if (due > TimeSpan.Zero)
            {
                await Task.Delay(due, cancellationToken);
            }

            var (nextIdle, nextKernel, nextUser) = Times();

            var busy = nextKernel - kernel + (nextUser - user) - (nextIdle - idle);
            var total = nextKernel - kernel + (nextUser - user);

            samples.Add(total == 0 ? 0 : (double)busy / total);
            (idle, kernel, user) = (nextIdle, nextKernel, nextUser);
        }

        return samples;
    }

    private static (ulong Idle, ulong Kernel, ulong User) Times() =>
        WindowsKernel.GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel, user) : throw new InvalidOperationException("GetSystemTimes failed.");
}
