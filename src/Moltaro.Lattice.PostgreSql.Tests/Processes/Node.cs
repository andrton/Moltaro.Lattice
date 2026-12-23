using System.Diagnostics;
using System.Text.Json;
using Moltaro.Lattice.TestNode;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.PostgreSql.Tests.Processes;

// The parent owns the process and keeps stdin open until the test decides how it ends.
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
        _errors = _process.StandardError.ReadToEndAsync();
    }

    public async Task<T> ReadAsync<T>()
    {
        var line = await _process.StandardOutput.ReadLineAsync().WaitAsync(TestWait.Bound);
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
