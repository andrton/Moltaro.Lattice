using System.Diagnostics;
using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp.Probes;

// The path of a master to its store, which goes silent for a while and loses nothing meanwhile. Without variables it is a proxy
// in front of a server in a container. A run by hand gives a real one: LATTICE_SILENT_STORE is a connection string over the path,
// LATTICE_SILENT_BESIDE one past it, and LATTICE_SILENT_CUT and LATTICE_SILENT_MEND are commands of the shell.
internal sealed class SilentPath : IAsyncDisposable
{
    private readonly NetworkProxy? _proxy;

    private SilentPath(NetworkProxy? proxy, string connectionString, string beside)
    {
        _proxy = proxy;
        ConnectionString = connectionString;
        Beside = beside;
    }

    public string ConnectionString { get; }

    // Reaches the same server while the path is silent.
    public string Beside { get; }

    public static async Task<SilentPath> OfAsync(EncryptedServer encrypted, bool tls)
    {
        if (Given("STORE") is { } store)
        {
            return new(null, Over(store, tls), Given("BESIDE") ?? store);
        }

        var server = await encrypted.StartedAsync();
        var proxy = new NetworkProxy(server.ConnectionString);
        return new(proxy, Over(proxy.ConnectionString, tls), server.ConnectionString);
    }

    public async Task CutAsync()
    {
        _proxy?.StopReceiving();
        _proxy?.HoldReplies();
        await RunAsync("CUT");
    }

    public async Task MendAsync()
    {
        _proxy?.ReleaseReplies();
        _proxy?.Restore();
        await RunAsync("MEND");
    }

    // The server ends the session of a client that has not answered for some 10 seconds, which one behind the proxy still does.
    public async Task NoticeAsync(string store)
    {
        if (_proxy is not null)
        {
            await PostgreSqlDatabase.EndLeadershipAsync(Beside, store);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_proxy is not null)
        {
            await _proxy.DisposeAsync();
        }
    }

    // With the connect timeout of the driver by default, not the minute that the lane gives.
    private static string Over(string connectionString, bool tls) => new NpgsqlConnectionStringBuilder(connectionString)
    {
        SslMode = tls ? SslMode.Require : SslMode.Disable,
        Timeout = new NpgsqlConnectionStringBuilder().Timeout,
    }.ConnectionString;

    private static string? Given(string name) => Environment.GetEnvironmentVariable($"LATTICE_SILENT_{name}");

    private static async Task RunAsync(string name)
    {
        if (Given(name) is not { } command)
        {
            return;
        }

        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", $"/d /c {command}")
            : new ProcessStartInfo("/bin/bash", ["-c", command]);
        using var shell = Process.Start(start)!;
        await shell.WaitForExitAsync().WaitAsync(TestWait.Bound);
        Assert.True(shell.ExitCode == 0, $"Exit {shell.ExitCode}: {command}");
    }
}
