using System.Globalization;

namespace Moltaro.Lattice.Measurements.Host;

// The two files of /proc through which the program reads a Linux machine, given as their text: the
// memory available, MemAvailable of /proc/meminfo, which the kernel states in kB, and the processor
// times of the whole machine, the first line of /proc/stat in clock ticks. Of that line the fields user,
// nice, system, idle, iowait, irq, softirq and steal make the total; guest and guest_nice are not added,
// since the kernel already counts them in user and nice. Idle is idle and iowait: a processor that waits
// for I/O runs nothing.
internal static class LinuxProc
{
    // The bytes of MemAvailable.
    public static long MemAvailableBytes(string meminfo)
    {
        ArgumentNullException.ThrowIfNull(meminfo);

        foreach (var line in meminfo.Split('\n'))
        {
            if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
            {
                var kilobytes = line["MemAvailable:".Length..].Replace("kB", "", StringComparison.Ordinal).Trim();

                return long.Parse(kilobytes, CultureInfo.InvariantCulture) * 1024;
            }
        }

        throw new InvalidOperationException("/proc/meminfo states no MemAvailable.");
    }

    // The idle and the total time of all processors together, from the line "cpu" of /proc/stat.
    public static ProcessorTimes ProcessorTimes(string stat)
    {
        ArgumentNullException.ThrowIfNull(stat);

        var fields = stat.Split('\n')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // The name and the eight fields from user to steal.
        if (fields.Length < 9 || fields[0] != "cpu")
        {
            throw new InvalidOperationException("/proc/stat does not begin with the processor times of the whole machine.");
        }

        var total = 0UL;

        for (var field = 1; field <= 8; field++)
        {
            total += ulong.Parse(fields[field], CultureInfo.InvariantCulture);
        }

        var idle = ulong.Parse(fields[4], CultureInfo.InvariantCulture) + ulong.Parse(fields[5], CultureInfo.InvariantCulture);

        return new ProcessorTimes(idle, total);
    }
}
