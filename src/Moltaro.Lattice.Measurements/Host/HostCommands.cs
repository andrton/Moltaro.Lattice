using System.Diagnostics;

namespace Moltaro.Lattice.Measurements.Host;

// The programs the driver starts on the host, git, dotnet and docker, each run to its end with its output
// collected. A program that ends with another code than 0 fails the run with what it wrote, since the
// driver cannot go on without what it was to do. A program whose wait is cancelled is ended.
internal static class HostCommands
{
    // Runs the program with the arguments and returns what it wrote to its standard output.
    public static async Task<string> RunAsync(string program, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");

        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // A program left running would go on after the driver has stopped waiting for it.
            process.Kill(entireProcessTree: true);
            throw;
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{program} {string.Join(' ', start.ArgumentList)} ended with {process.ExitCode}: {await error}{await output}");
        }

        return await output;
    }
}
