using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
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

    // The engine bounds each call of the provider; a command timeout of the driver would end a commit that the store
    // keeps taking. Npgsql's default of 30 s is the value of the second row.
    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public void A_connection_string_that_sets_Command_Timeout_is_refused_at_construction_with_the_keyword_in_the_message(int seconds)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            new LatticePostgreSqlProvider($"Host=localhost;Command Timeout={seconds}", "inventory"));

        Assert.Contains("Command Timeout", error.Message);
        Assert.Contains("PersistenceAttemptTimeout", error.Message);
    }

    [PostgreSqlFact]
    public async Task A_late_negotiation_reply_after_cancellation_closes_the_socket_without_sending_store_commands()
    {
        using var listener = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(listener.Start);
        var address = (IPEndPoint)listener.LocalEndpoint;
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = address.Address.ToString(),
            Port = address.Port,
            Username = "test",
            SslMode = SslMode.Prefer,
            GssEncryptionMode = GssEncryptionMode.Disable,
            Timeout = 30,
        };
        var provider = new LatticePostgreSqlProvider(settings.ConnectionString, "inventory");
        using var cancel = new CancellationTokenSource();
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var opening = provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, cancel.Token).AsTask();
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
