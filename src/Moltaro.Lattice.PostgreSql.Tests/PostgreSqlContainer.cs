using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests;

// Only tests that need control of the whole server use this isolated Docker instance.
// Its data stays in the same container across restart. Docker may choose a new host port.
// On a network of its own it is reached at its address there, which only a Linux Docker host routes to, and that
// network can be cut and restored.
internal sealed class PostgreSqlContainer : IAsyncDisposable
{
    private readonly string _name = $"lattice_{Guid.NewGuid():N}";
    private readonly string _password = Guid.NewGuid().ToString("N");
    private readonly bool _ownNetwork;

    private PostgreSqlContainer(bool ownNetwork)
    {
        _ownNetwork = ownNetwork;
    }

    public string ConnectionString { get; private set; } = null!;

    // The image gives the version of the server: PostgreSQL 18 unless a test names another.
    public static async Task<PostgreSqlContainer> StartAsync(bool ownNetwork = false, string image = "postgres:18")
    {
        var server = new PostgreSqlContainer(ownNetwork);
        try
        {
            // The engine version confirms reachability without the host inventory that can time out under load.
            await server.DockerAsync("version", "--format", "{{.Server.Version}}");
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            Assert.Skip($"Docker is not available for the isolated PostgreSQL server. {error.Message}");
        }

        if (ownNetwork)
        {
            await server.DockerAsync("network", "create", server._name);
        }

        string[] place = ownNetwork ? ["--network", server._name] : ["--publish", "127.0.0.1::5432"];
        await server.DockerAsync(["run", "--detach", "--name", server._name, .. place,
            "--env", "POSTGRES_PASSWORD", "--env", $"POSTGRES_DB={server._name}",
            "--health-cmd", "pg_isready -h 127.0.0.1 -U postgres", "--health-interval", "1s", image]);
        try
        {
            await server.WaitForServerAsync();
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    public async Task RestartAsync()
    {
        await DockerAsync("restart", _name);
        await WaitForServerAsync();
    }

    // The server loses its network without a word to either side, as a dropped path does.
    public Task CutNetworkAsync() => DockerAsync("network", "disconnect", _name, _name);

    public async Task RestoreNetworkAsync()
    {
        await DockerAsync("network", "connect", _name, _name);
        await WaitForServerAsync();
    }

    // Runs one statement in the container, which reaches the server without its network, and returns its result.
    public Task<string> QueryAsync(string sql) =>
        DockerAsync("exec", _name, "psql", "-U", "postgres", "-d", _name, "-At", "-c", sql);

    public async ValueTask DisposeAsync()
    {
        await DockerAsync("rm", "--force", "--volumes", _name);
        if (_ownNetwork)
        {
            await DockerAsync("network", "rm", _name);
        }
    }

    private async Task WaitForServerAsync()
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        while (await DockerAsync("inspect", "--format", "{{.State.Health.Status}}", _name) != "healthy")
        {
            await Task.Delay(200, limit.Token);
        }

        var endpoint = _ownNetwork
            ? new IPEndPoint(IPAddress.Parse(await DockerAsync(
                "inspect", "--format", $"{{{{(index .NetworkSettings.Networks \"{_name}\").IPAddress}}}}", _name)), 5432)
            : IPEndPoint.Parse(await DockerAsync("port", _name, "5432/tcp"));
        ConnectionString = new NpgsqlConnectionStringBuilder
        {
            Host = endpoint.Address.ToString(),
            Port = endpoint.Port,
            Database = _name,
            Username = "postgres",
            Password = _password,
            Pooling = false
        }.ConnectionString;
    }

    private async Task<string> DockerAsync(params string[] arguments)
    {
        var info = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["POSTGRES_PASSWORD"] = _password;
        using var process = Process.Start(info)!;
        var output = OwnThread.Run(process.StandardOutput.ReadToEnd);
        var errors = OwnThread.Run(process.StandardError.ReadToEnd);
        try
        {
            await process.WaitForExitAsync().WaitAsync(TestWait.Bound);
        }
        catch (TimeoutException)
        {
            process.Kill();
            throw;
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Docker {arguments[0]} failed. {await errors}");
        }

        return (await output).Trim();
    }
}
