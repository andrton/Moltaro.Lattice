using System.Diagnostics;

namespace Moltaro.Lattice.Engine.Tests;

// The start of this test application again, in a process of its own, for one test method: for a test whose
// measurement must run where nothing else runs, or under a setting of the runtime the running process does
// not have. The application runs from its own executable, or through the host of the runtime, as
// `dotnet Moltaro.Lattice.Engine.Tests.dll`; then the path of the process is the host, which needs `exec`
// and the test assembly before the arguments of the application. Standard output and error are redirected,
// for the test to read; the caller adds its other arguments and its environment.
internal static class TestApplication
{
    public static ProcessStartInfo ForMethod(string method)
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

        return start;
    }
}
