using System.Globalization;

namespace Moltaro.Lattice.Measurements.Footprint;

// The memory of the whole process of a side at one point, reported beside the footprint and never in the
// ratio of the memory gate: it holds the runtime, the code and whatever the process allocated on the way,
// which no side retains. The resident set comes from the runtime; inside a container, the current and the
// peak charge of its control group come from memory.current and memory.peak of cgroup v2, which are null
// where the process runs in no such group.
internal sealed record ProcessTotals(long ResidentBytes, long? GroupCurrentBytes, long? GroupPeakBytes)
{
    private const string Group = "/sys/fs/cgroup";

    public static ProcessTotals Read() => new(Environment.WorkingSet, GroupValue("memory.current"), GroupValue("memory.peak"));

    private static long? GroupValue(string name)
    {
        var path = Path.Combine(Group, name);

        return File.Exists(path) ? long.Parse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture) : null;
    }
}
