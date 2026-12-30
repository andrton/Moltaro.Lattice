using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

// Windows refuses the one connect that meets the end of its ports (EndOfPorts), and no shortage is behind it: the open of a
// store reaches the server all the same. The server here is a listener that ends every connection.
public sealed class RefusedPortTests
{
    [Fact]
    public async Task An_open_reaches_the_server_also_when_the_system_refuses_a_port_once()
    {
        using var end = EndOfPorts.Hold();
        await using var listener = new EndingListener(LoopbackAddresses.Next());

        // One connect for each open: the driver does not try again without encryption.
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = listener.EndPoint.Address.ToString(),
            Port = listener.EndPoint.Port,
            Username = "test",
            SslMode = SslMode.Disable,
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
        var provider = new LatticePostgreSqlProvider(settings.ConnectionString, "inventory");

        await end.PassAsync(listener, async () => await Assert.ThrowsAsync<LatticeException>(() =>
            provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, CancellationToken.None).AsTask()));
    }
}
