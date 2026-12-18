using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

public sealed class ConnectionDeadlineTests
{
    [Fact]
    public void The_driver_must_have_a_finite_deadline_during_connection_negotiation()
    {
        var error = Assert.Throws<ArgumentException>(() =>
            new LatticePostgreSqlProvider("Host=localhost;Timeout=0", "inventory"));
        Assert.Contains("Timeout", error.Message);
        _ = new LatticePostgreSqlProvider("Host=localhost;Timeout=1", "inventory");
    }

    // A command without a deadline would hold the maintenance of the base for as long as the network is silent.
    [Fact(Skip = ReviewFixes.NotImplemented)]
    public void Every_command_must_have_a_finite_deadline()
    {
        var error = Assert.Throws<ArgumentException>(() =>
            new LatticePostgreSqlProvider("Host=localhost;Command Timeout=0", "inventory"));
        Assert.Contains("Command Timeout", error.Message);
        _ = new LatticePostgreSqlProvider("Host=localhost;Command Timeout=1", "inventory");
    }

    [PostgreSqlFact]
    public async Task A_late_negotiation_reply_after_cancellation_closes_the_socket_without_sending_store_commands()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Username = "test",
            SslMode = SslMode.Prefer,
            GssEncryptionMode = GssEncryptionMode.Disable,
            Timeout = 30,
        };
        var provider = new LatticePostgreSqlProvider(settings.ConnectionString, "inventory");
        using var cancel = new CancellationTokenSource();
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var opening = provider.OpenAsync(new byte[] { 1 }, cancel.Token).AsTask();
        using var peer = await listener.AcceptTcpClientAsync(bound.Token);
        var stream = peer.GetStream();
        var request = new byte[8];
        await stream.ReadExactlyAsync(request, bound.Token);
        Assert.Equal(new byte[] { 0, 0, 0, 8, 4, 210, 22, 47 }, request); // PostgreSQL SSLRequest.

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening).WaitAsync(bound.Token);

        // Only now answer the negotiation. The cancelled open must never proceed to SQL.
        await stream.WriteAsync("N"u8.ToArray(), bound.Token);
        Assert.Equal(0, await stream.ReadAsync(request, bound.Token));
    }
}
