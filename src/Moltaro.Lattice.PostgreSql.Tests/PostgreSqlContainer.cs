using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests;

// Only tests that need control of the whole server use this isolated Docker instance. Its data and its port stay the same
// across a restart. A server that is not published is reached at its address on a network of its own, which only a Linux
// Docker host routes to, and that network can be cut and restored.
internal sealed class PostgreSqlContainer : IAsyncDisposable
{
    private readonly string _name = $"lattice_{Guid.NewGuid():N}";
    private readonly string _image;
    private readonly string _database;
    private readonly string _password;
    private readonly string? _network;
    private readonly int? _port;

    private PostgreSqlContainer(string image, bool ownNetwork, bool published)
    {
        _image = image;
        _database = _name;
        _password = Guid.NewGuid().ToString("N");
        _network = ownNetwork ? _name : null;
        _port = published ? FreePort() : null;
    }

    // For a standby: its data are a copy of those of the primary.
    private PostgreSqlContainer(PostgreSqlContainer primary)
    {
        _image = primary._image;
        _database = primary._database;
        _password = primary._password;
        _network = primary._network;
        _port = FreePort();
    }

    public IPEndPoint Endpoint { get; private set; } = null!;

    public string ConnectionString => new NpgsqlConnectionStringBuilder
    {
        Host = Endpoint.Address.ToString(),
        Port = Endpoint.Port,
        Database = _database,
        Username = "postgres",
        Password = _password,
        Pooling = false
    }.ConnectionString;

    // The image gives the version of the server: PostgreSQL 18 unless a test names another.
    public static async Task<PostgreSqlContainer> StartAsync(
        bool ownNetwork = false, bool published = true, string image = "postgres:18")
    {
        var server = new PostgreSqlContainer(image, ownNetwork, published);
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

        await server.RunAsync(["--env", $"POSTGRES_DB={server._database}"], []);
        return server;
    }

    // For a server on a network of its own: another on that network, made of a copy of this one, which it follows as a
    // streaming standby under the application name given. Dispose it before this one, with which the network goes. This one keeps
    // what a standby that stops receiving has missed, which a checkpoint would otherwise remove.
    public async Task<PostgreSqlContainer> StartStandbyAsync(string applicationName)
    {
        // The image lets a client in from anywhere, and a standby from the server itself alone.
        await ExecuteAsync("""
            COPY (SELECT 'host replication all all scram-sha-256') TO PROGRAM 'cat >> "$PGDATA/pg_hba.conf"'
            """);
        await ExecuteAsync("ALTER SYSTEM SET wal_keep_size = '512MB'");
        await ReloadAsync();

        var standby = new PostgreSqlContainer(this);
        var source = $"host={_name} user=postgres application_name={applicationName}";
        var copy = $"pg_basebackup --pgdata \"$PGDATA\" --write-recovery-conf --checkpoint fast --no-sync --dbname '{source}'";
        await standby.RunAsync(["--user", "postgres"],
            ["bash", "-c", $"PGPASSWORD=\"$POSTGRES_PASSWORD\" {copy} && exec postgres -c wal_retrieve_retry_interval=100ms"]);
        return standby;
    }

    public async Task RestartAsync()
    {
        await DockerAsync("restart", _name);
        await WaitForServerAsync();
    }

    // Ends every process of the server at once, as a crash of its machine does.
    public Task KillAsync() => DockerAsync("kill", _name);

    public async Task StartAgainAsync()
    {
        await DockerAsync("start", _name);
        await WaitForServerAsync();
    }

    // Loads the changed configuration. The server only takes note of the request; a session that began after the load shows
    // its time, and every process of the server was told of it before that session began.
    public async Task ReloadAsync()
    {
        const string LoadTime = "SELECT pg_conf_load_time()";
        var earlier = await AskAsync<DateTime>(LoadTime);
        await ExecuteAsync("SELECT pg_reload_conf()");
        await Eventually.HoldsAsync(async _ => await AskAsync<DateTime>(LoadTime) > earlier, "The server did not load its configuration.");
    }

    // Makes every later commit of the server wait for the standby of that name, which nobody may have, or for none when the
    // name is empty. A commit goes by a flag that the checkpointer sets once it has loaded the configuration, which it does
    // before it makes the checkpoint asked for here.
    public async Task RequireStandbyAsync(string name)
    {
        await ExecuteAsync($"ALTER SYSTEM SET synchronous_standby_names = '{name}'");
        await ReloadAsync();
        await ExecuteAsync("CHECKPOINT");
    }

    // One statement over a connection of its own, which nothing that a test does to other connections touches.
    public Task ExecuteAsync(string sql) => OnOwnConnectionAsync(sql, command => command.ExecuteNonQueryAsync());

    // The same for one value.
    public async Task<T> AskAsync<T>(string sql) => (T)(await OnOwnConnectionAsync(sql, command => command.ExecuteScalarAsync()))!;

    // The server loses its network without a word to either side, as a dropped path does.
    public Task CutNetworkAsync() => DockerAsync("network", "disconnect", _name, _name);

    public async Task RestoreNetworkAsync()
    {
        await DockerAsync("network", "connect", _name, _name);
        await WaitForServerAsync();
    }

    // Runs one statement in the container, which reaches the server without its network, and returns its result.
    public Task<string> QueryAsync(string sql) =>
        DockerAsync("exec", _name, "psql", "-U", "postgres", "-d", _database, "-At", "-c", sql);

    public async ValueTask DisposeAsync()
    {
        await DockerAsync("rm", "--force", "--volumes", _name);
        if (_network == _name)
        {
            await DockerAsync("network", "rm", _name);
        }
    }

    private async Task RunAsync(string[] options, string[] command)
    {
        string[] network = _network is null ? [] : ["--network", _network];
        string[] port = _port is null ? [] : ["--publish", $"127.0.0.1:{_port}:5432"];
        try
        {
            await DockerAsync(["run", "--detach", "--name", _name, .. network, .. port, "--env", "POSTGRES_PASSWORD", .. options,
                _image, .. command]);
            await WaitForServerAsync();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private async Task WaitForServerAsync()
    {
        Endpoint = _port is { } port
            ? new IPEndPoint(IPAddress.Loopback, port)
            : new IPEndPoint(IPAddress.Parse(await DockerAsync(
                "inspect", "--format", $"{{{{(index .NetworkSettings.Networks \"{_network}\").IPAddress}}}}", _name)), 5432);
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await AskAsync<bool>("SELECT true");
                return;
            }
            catch (NpgsqlException) when (waited.Elapsed < TestWait.Bound)
            {
                await Task.Delay(10);
            }
        }
    }

    // Docker gives a port of its own choice anew at each start. This one is below the ranges from which Linux and Windows
    // give a port to whoever asks for any, so that nothing takes it while the server is stopped.
    private static int FreePort()
    {
        while (true)
        {
            using var listener = new TcpListener(IPAddress.Loopback, Random.Shared.Next(20_000, 32_768));
            try
            {
                listener.Start();
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch (SocketException)
            {
                // Something listens there; another number follows.
            }
        }
    }

    private async Task<T> OnOwnConnectionAsync<T>(string sql, Func<NpgsqlCommand, Task<T>> run)
    {
        var bound = (int)TestWait.Bound.TotalSeconds;
        var settings = new NpgsqlConnectionStringBuilder(ConnectionString) { Timeout = bound, CommandTimeout = bound };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand(sql, connection);
        return await run(command);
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
