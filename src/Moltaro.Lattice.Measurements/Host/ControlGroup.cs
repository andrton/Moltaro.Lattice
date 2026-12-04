namespace Moltaro.Lattice.Measurements.Host;

// The files of the cgroup v2 control group of the process, as a container on Linux sees its own group at
// /sys/fs/cgroup. A value is the text of its file without the line end, null where the process runs in
// no such group: on a host that is not Linux, or outside a container.
internal static class ControlGroup
{
    private const string Folder = "/sys/fs/cgroup";

    public static string? Value(string name)
    {
        var path = Path.Combine(Folder, name);

        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }
}
