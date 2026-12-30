using System.ComponentModel;
using System.Reflection;

namespace Moltaro.Lattice.Measurements.Host;

// The working tree of Git the program is started in: its commit, and whether it has changes that are not committed.
internal sealed record SourceTree(string Commit, bool Dirty)
{
    // Asks Git in the current directory; fails where Git is not there or the directory is in no repository.
    public static async Task<SourceTree> ReadAsync(CancellationToken cancellationToken)
    {
        var commit = (await HostCommands.RunAsync("git", ["rev-parse", "HEAD"], cancellationToken)).Trim();
        var status = await HostCommands.RunAsync("git", ["status", "--porcelain"], cancellationToken);

        return new SourceTree(commit, status.Length > 0);
    }

    // What code a report measured, for its header. The program can be started in another tree than it was built in, or
    // built before the tree changed, so the commit its build recorded and the tree of now are told apart.
    public static async Task<IReadOnlyList<string>> DescribeAsync(CancellationToken cancellationToken)
    {
        var version = typeof(SourceTree).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var built = version?.Split('+') is [_, var recorded] ? recorded : "not known";
        string started;

        try
        {
            var tree = await ReadAsync(cancellationToken);
            started = $"{tree.Commit}, {(tree.Dirty ? "with changes that are not committed" : "clean")}";
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            // No Git, or no repository: a copied tree or a container.
            started = "not known";
        }

        return
        [
            $"Commit checked out when the program was built (changes not committed then are not recorded): {built}",
            $"Commit of the working tree at the start: {started}",
        ];
    }
}
