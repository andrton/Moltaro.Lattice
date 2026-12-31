using System.Diagnostics;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp.Probes;

// The path of a master to its store, which goes silent for a while and loses nothing meanwhile, or loses a connection for good.
// It is a proxy in front of a server in a container, or of the one that LATTICE_SILENT_STORE names. A run by hand gives a real
// path with LATTICE_SILENT_CUT, _MEND and _LOSE, commands of the shell: _STORE leads over it then, and _BESIDE past it.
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
        var store = Given("STORE") ?? (await encrypted.StartedAsync()).ConnectionString;
        if (Given("CUT") is not null)
        {
            return new(null, Over(store, tls), Given("BESIDE") ?? store);
        }

        // The systems of both sides take little ahead of the proxy, so that a large write is stuck while it is still being sent.
        var proxy = new NetworkProxy(store, buffer: 64 * 1024);
        return new(proxy, Over(proxy.ConnectionString, tls), store);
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

    // The connections open now go silent for good once the server has been given so many bytes from now on. How much of a write
    // passes on a real path is not known, and LoseAsync alone cuts it.
    public Task SilentAtByteAsync(int bytes)
    {
        if (_proxy is null)
        {
            return Task.CompletedTask;
        }

        var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _proxy.AtByte(bytes, () =>
        {
            _proxy.SilenceOpen();
            silent.SetResult();
        });
        return silent.Task;
    }

    // The connections open now are silent for good, and new ones pass.
    public async Task LoseAsync()
    {
        Assert.SkipWhen(_proxy is null && Given("LOSE") is null, "LATTICE_SILENT_LOSE does not say how the real path loses a connection.");
        _proxy?.SilenceOpen();
        await RunAsync("LOSE");
    }

    // The system of the client gives the lost connections up, at the latest once a test has seen what it wants.
    public void EndLost() => _proxy?.CutSilent();

    // The process of the server that holds the store.
    public async Task<int> LeaderAsync(string store)
    {
        await using var connection = new NpgsqlConnection(Beside);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var leader = new NpgsqlCommand(PostgreSqlDatabase.StoreLockBackend, connection);
        leader.Parameters.AddWithValue(store);
        return (int)(await leader.ExecuteScalarAsync())!;
    }

    // Returns once the server has ended the process of a silent client, which frees the store. On a real path the server does it
    // by itself, after some 10 seconds, on Windows after some 25; the proxy still answers for the client, so there it is told.
    public async Task NoticeAsync(int process)
    {
        await using var connection = new NpgsqlConnection(Beside);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        if (_proxy is null)
        {
            await using var ended = new NpgsqlCommand("SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE pid = $1)", connection);
            ended.Parameters.AddWithValue(process);
            await Eventually.HoldsAsync(async token => (bool)(await ended.ExecuteScalarAsync(token))!, "The server keeps the process of a silent client.");
            return;
        }

        await using var end = new NpgsqlCommand("SELECT pg_terminate_backend($1, 10000)", connection);
        end.Parameters.AddWithValue(process);
        await end.ExecuteScalarAsync();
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
