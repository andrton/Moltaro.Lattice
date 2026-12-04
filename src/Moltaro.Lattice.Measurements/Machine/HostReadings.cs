using System.Diagnostics;
using Moltaro.Lattice.Measurements.Host;

namespace Moltaro.Lattice.Measurements.Machine;

// The readings of the check of the machine, taken on the host before a gate run: the free memory of the
// host, the utilization of its processors, one sample each interval over the quiet window, the memory
// available where the containers run, MemAvailable of /proc/meminfo read in a throwaway container of the
// node's image, and the running containers from docker ps. No container of the runs runs while the
// readings are taken, so every running container is foreign.
//
// The host is read on one of two platforms, chosen once where the readings start. On Windows the free
// memory comes from GlobalMemoryStatusEx and the processor times from GetSystemTimes, and the containers
// run in a virtual machine of their own. On Linux both come from /proc, and Docker runs the containers on
// the host's own kernel: the memory read in a container is then the host's, and the two readings of
// memory are of one machine (Describe says so in the report).
internal static class HostReadings
{
    public static async Task<MachineReadings> ReadAsync(MachineThresholds thresholds, string image, CancellationToken cancellationToken)
    {
        var windows = Platform();

        var foreign = (await HostCommands.RunAsync("docker", ["ps", "--format", "{{.Names}}"], cancellationToken))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var meminfo = await HostCommands.RunAsync("docker", ["run", "--rm", "--pull", "never", "--entrypoint", "cat", image, "/proc/meminfo"], cancellationToken);
        var samples = await ProcessorAsync(thresholds, windows, cancellationToken);

        return new MachineReadings(HostAvailable(windows), LinuxProc.MemAvailableBytes(meminfo), samples, foreign);
    }

    // What the report states of the host: the Docker engine that runs the containers, as docker info
    // reports it, and what the readings of memory are on this platform.
    public static async Task<string> DescribeAsync(CancellationToken cancellationToken)
    {
        var windows = Platform();
        var docker = (await HostCommands.RunAsync("docker",
            ["info", "--format", "Docker Engine {{.ServerVersion}}, {{.OSType}}/{{.Architecture}}, kernel {{.KernelVersion}}, {{.OperatingSystem}}"],
            cancellationToken)).Trim();

        var readings = windows
            ? "the check of the machine reads the free memory of the Windows host and, in a container, of the virtual machine the containers run in"
            : "the containers run on the host's own Linux kernel, so the host and the virtual machine of the check of the machine are one machine: " +
              "both free memories are MemAvailable of that kernel, read on the host and in a container";

        return $"{docker}; {readings}";
    }

    // Whether the host is Windows; otherwise it is Linux. Any other host is refused.
    private static bool Platform()
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        if (OperatingSystem.IsLinux())
        {
            return false;
        }

        throw new PlatformNotSupportedException("The check of the machine reads a Windows or a Linux host.");
    }

    private static long HostAvailable(bool windows) =>
        windows ? (long)WindowsMemoryStatus.Read().AvailablePhysical : LinuxProc.MemAvailableBytes(File.ReadAllText("/proc/meminfo"));

    // The utilization of the whole machine in each interval of the window, from 0 to 1, oldest first.
    private static async Task<List<double>> ProcessorAsync(MachineThresholds thresholds, bool windows, CancellationToken cancellationToken)
    {
        var count = (int)(thresholds.QuietWindow.Ticks / thresholds.SampleInterval.Ticks);
        var samples = new List<double>(count);
        var times = Times(windows);
        var clock = Stopwatch.StartNew();

        for (var sample = 1; sample <= count; sample++)
        {
            var due = thresholds.SampleInterval * sample - clock.Elapsed;

            if (due > TimeSpan.Zero)
            {
                await Task.Delay(due, cancellationToken);
            }

            var next = Times(windows);

            var total = next.Total - times.Total;
            var busy = total - (next.Idle - times.Idle);

            samples.Add(total == 0 ? 0 : (double)busy / total);
            times = next;
        }

        return samples;
    }

    // Windows counts idle time inside kernel time, so the total is kernel and user.
    private static ProcessorTimes Times(bool windows)
    {
        if (!windows)
        {
            return LinuxProc.ProcessorTimes(File.ReadAllText("/proc/stat"));
        }

        return WindowsKernel.GetSystemTimes(out var idle, out var kernel, out var user)
            ? new ProcessorTimes(idle, kernel + user)
            : throw new InvalidOperationException("GetSystemTimes failed.");
    }
}
