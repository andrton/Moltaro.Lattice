using System.ComponentModel;
using System.Diagnostics;
using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests;

// Only tests that need control of the whole server use this isolated Docker instance.
// Its data stays in the same container across restart. Docker may choose a new host port.
internal sealed class PostgreSqlContainer : IAsyncDisposable
{
    private readonly string _name = $"lattice_{Guid.NewGuid():N}";
    private readonly string _password = Guid.NewGuid().ToString("N");

    public string ConnectionString { get; private set; } = null!;

    public static async Task<PostgreSqlContainer> StartAsync()
    {
        var server = new PostgreSqlContainer();
        try
        {
            // The engine version confirms reachability without the host inventory that can time out under load.
            await server.DockerAsync("version", "--format", "{{.Server.Version}}");
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            Assert.Skip($"Docker is not available for the isolated PostgreSQL server. {error.Message}");
        }

        await server.DockerAsync("run", "--detach", "--name", server._name,
            "--publish", "127.0.0.1::5432", "--env", "POSTGRES_PASSWORD", "--env", $"POSTGRES_DB={server._name}",
            "--health-cmd", "pg_isready -h 127.0.0.1 -U postgres", "--health-interval", "1s", "postgres:18");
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

    public async ValueTask DisposeAsync() => await DockerAsync("rm", "--force", "--volumes", _name);

    private async Task WaitForServerAsync()
    {
        using var limit = new CancellationTokenSource(TestWait.Bound);
        while (await DockerAsync("inspect", "--format", "{{.State.Health.Status}}", _name) != "healthy")
        {
            await Task.Delay(200, limit.Token);
        }

        var address = await DockerAsync("port", _name, "5432/tcp");
        var endpoint = System.Net.IPEndPoint.Parse(address);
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
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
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
