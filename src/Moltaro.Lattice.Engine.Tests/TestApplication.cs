using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.Engine.Tests;

// The start of this test application again, in a process of its own, for one test method: for a test whose
// measurement must run where nothing else runs, or under a setting of the runtime the running process does
// not have. The application runs from its own executable, or through the host of the runtime, as
// `dotnet Moltaro.Lattice.Engine.Tests.dll`; then the path of the process is the host, which needs `exec`
// and the test assembly before the arguments of the application. Standard output and error are redirected,
// for the test to read.
internal static class TestApplication
{
    // How long a method run alone may take by default before its process is killed: the application finds the
    // tests of this assembly and runs the method, in two to six seconds on a workstation (Windows x64, Release
    // and Debug).
    private static readonly TimeSpan AloneTimeout = TimeSpan.FromMinutes(2);

    private const string PoolVariable = "LATTICE_TEST_POOL_ADDS_FOR_WAITS_ALONE";

    // The environment of a process whose thread pool goes beyond its least number of threads only to make up for those that
    // wait for a task. It otherwise also adds one or two a second when its work stands still, for whatever reason. The runtime
    // takes these settings from its configuration alone and reads them when the pool starts, so the process hands them on
    // before anything else runs.
    public static IReadOnlyDictionary<string, string> PoolThatAddsForWaitsAlone { get; } =
        new Dictionary<string, string> { [PoolVariable] = "1" };

    [ModuleInitializer]
    internal static void TakeOverThePoolSetting()
    {
        if (Environment.GetEnvironmentVariable(PoolVariable) is not null)
        {
            AppContext.SetSwitch("System.Threading.ThreadPool.DisableStarvationDetection", true);
            AppContext.SetSwitch("System.Threading.ThreadPool.HillClimbing.Disable", true);

            // Otherwise the pool adds none at once while other programs hold most of the memory of the computer.
            AppContext.SetSwitch("System.Threading.ThreadPool.Blocking.IgnoreMemoryUsage", true);
        }
    }

    // Runs the test method named, explicit or not, in a process of its own with the environment given beside the
    // one of this process, asserts that its cases all ran and passed, and returns its output. Started without the
    // switches of a server of the Microsoft Testing Platform, the application runs the console runner of xUnit,
    // and these are its switches: explicit tests as well, what the method writes shown as it runs, and no colors,
    // no logo and no reporter that the environment chooses, so that its summary reads the same on every platform.
    public static Task<string> RunAloneAsync(string method, int cases, TimeSpan? bound = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        var host = Environment.ProcessPath!;
        var start = new ProcessStartInfo(host) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };

        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add(typeof(TestApplication).Assembly.Location);
        }

        start.ArgumentList.Add("-method");
        start.ArgumentList.Add(method);
        start.ArgumentList.Add("-explicit");
        start.ArgumentList.Add("on");
        start.ArgumentList.Add("-showliveoutput");
        start.ArgumentList.Add("-noColor");
        start.ArgumentList.Add("-noLogo");
        start.ArgumentList.Add("-noAutoReporters");

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        return RunAsync(start, cases, bound ?? AloneTimeout);
    }

    // Runs the process, asserts that it ended with the exit code 0 and that the runner reports the given number of
    // cases, every one passed, and returns its output, the standard output before the standard error. A process
    // that has not ended within the timeout is killed, and the test fails with its output.
    private static async Task<string> RunAsync(ProcessStartInfo start, int cases, TimeSpan timeout)
    {
        using var process = Process.Start(start)!;
        var output = OwnThread.Run(process.StandardOutput.ReadToEnd);
        var error = OwnThread.Run(process.StandardError.ReadToEnd);
        using var bound = new CancellationTokenSource(timeout);

        try
        {
            await process.WaitForExitAsync(bound.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();

            Assert.Fail($"The test application in a process of its own did not end within {timeout} and was killed. Its output:{Environment.NewLine}{await output}{await error}");
        }

        var report = await output + await error;
        var allPassed = string.Create(CultureInfo.InvariantCulture, $"Total: {cases}, Errors: 0, Failed: 0, Skipped: 0, Not Run: 0");
        Assert.True(process.ExitCode == 0 && report.Contains(allPassed, StringComparison.Ordinal),
            $"The test application in a process of its own ended with the exit code {process.ExitCode}, where {cases} passed cases were expected. Its output:{Environment.NewLine}{report}");

        return report;
    }
}
