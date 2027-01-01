using System.Diagnostics;
using System.Text.Json;
using Moltaro.Lattice.TestNode;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.PostgreSql.Tests.Processes;

// The parent owns the process and keeps stdin open until the test decides how it ends. It reads the output on threads
// of its own: on Windows such a read holds its thread, and a few nodes would take every thread the pool starts with.
internal sealed class Node : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task<string> _errors;
    private bool _killed;

    public Node(string command, string? connectionString = null, string? store = null)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { typeof(MasterReport).Assembly.Location, command }
        };
        if (store is not null)
        {
            info.ArgumentList.Add(store);
        }

        info.Environment[PostgreSqlLane.Variable] = connectionString;
        _process = Process.Start(info)!;
        _errors = OwnThread.Run(_process.StandardError.ReadToEnd);
    }

    public async Task<T> ReadAsync<T>()
    {
        var line = await OwnThread.Run(_process.StandardOutput.ReadLine).WaitAsync(TestWait.Bound);
        if (line is null)
        {
            throw new InvalidOperationException($"Node stopped before Ready. {await _errors.WaitAsync(TestWait.Bound)}");
        }

        return JsonSerializer.Deserialize<T>(line)!;
    }

    public void CloseInput() => _process.StandardInput.Close();

    // Stops the whole process where it is, and lets it go on. A frozen process can still be killed.
    public void Freeze() => ProcessPause.Begin(_process);

    public void GoOn() => ProcessPause.End(_process);

    // The process ends by itself, while the test still holds its input.
    public async Task EndsByItselfAsync(string beside)
    {
        await _process.WaitForExitAsync().WaitAsync(TestWait.Bound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!_process.HasExited)
        {
            await KillAsync();
            Assert.Fail($"The process did not end by itself beside {beside}.");
        }

        Assert.True(_process.ExitCode == 0, await _errors);
    }

    public async Task KillAsync()
    {
        _process.Kill();
        _killed = true;
        await _process.WaitForExitAsync().WaitAsync(TestWait.Bound);
        Assert.NotEqual(0, _process.ExitCode);
    }

    public async ValueTask DisposeAsync()
    {
        using (_process)
        {
            if (_killed)
            {
                return;
            }

            _process.StandardInput.Close();
            try
            {
                await _process.WaitForExitAsync().WaitAsync(TestWait.Bound);
                Assert.True(_process.ExitCode == 0, await _errors);
            }
            finally
            {
                if (!_process.HasExited)
                {
                    _process.Kill();
                }
            }
        }
    }
}
