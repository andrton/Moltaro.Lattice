using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// A PostgreSQL server that speaks TLS, which the one of the lane need not, with the certificate that its image brings. The
// first test that asks for it starts it, so that without Docker each test skips itself.
public sealed class EncryptedServer : IAsyncDisposable
{
    private readonly Lazy<Task<PostgreSqlContainer>> _server = new(StartAsync);

    internal Task<PostgreSqlContainer> StartedAsync() => _server.Value;

    // Through the proxy, over TLS or plain. The driver waits ten minutes for the answer to its cancel request.
    internal static string ConnectionString(NetworkProxy proxy, bool encrypted) => new NpgsqlConnectionStringBuilder(proxy.ConnectionString)
    {
        SslMode = encrypted ? SslMode.Require : SslMode.Disable,
        GssEncryptionMode = GssEncryptionMode.Disable,
        Timeout = 600,
    }.ConnectionString;

    public async ValueTask DisposeAsync()
    {
        if (_server is { IsValueCreated: true, Value.IsCompletedSuccessfully: true })
        {
            await (await _server.Value).DisposeAsync();
        }
    }

    private static async Task<PostgreSqlContainer> StartAsync()
    {
        var server = await PostgreSqlContainer.StartAsync();
        await server.ExecuteAsync("ALTER SYSTEM SET ssl_cert_file = '/etc/ssl/certs/ssl-cert-snakeoil.pem'");
        await server.ExecuteAsync("ALTER SYSTEM SET ssl_key_file = '/etc/ssl/private/ssl-cert-snakeoil.key'");
        await server.ExecuteAsync("ALTER SYSTEM SET ssl = on");
        await server.ReloadAsync();
        await Eventually.HoldsAsync(async _ => await server.AskAsync<string>("SHOW ssl") == "on", "The server does not speak TLS.");
        return server;
    }
}
