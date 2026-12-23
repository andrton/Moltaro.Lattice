using System.Globalization;

namespace Moltaro.Lattice.Engine.Children;

// How many descriptors this process may have open, as Linux tells it in the file of the limits of a process: the soft
// limit, which the .NET runtime has raised to the hard one when it started. Null means no bound: the limit is
// "unlimited", the file cannot be read, or the system is another one.
internal static class DescriptorLimit
{
    private const string Name = "Max open files";

    public static long? OfThisProcess() => OperatingSystem.IsLinux() ? Read("/proc/self/limits") : null;

    public static long? Read(string path)
    {
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The line has the name, the soft limit, the hard limit and the unit, parted by spaces.
    public static long? Parse(string limits)
    {
        var line = limits.Split('\n').FirstOrDefault(line => line.StartsWith(Name, StringComparison.Ordinal));
        var soft = line?[Name.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

        return long.TryParse(soft, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) ? limit : null;
    }
}
