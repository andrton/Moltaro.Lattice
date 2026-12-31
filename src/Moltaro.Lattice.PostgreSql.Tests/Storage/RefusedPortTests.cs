using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Storage;

// Windows refuses the one connect that meets the end of its ports (EndOfPorts), and no shortage is behind it: the open of a
// store reaches the server all the same, also where the system remembers a connection from the port the connect comes to,
// which it refuses with an error of its own. The server here is a listener that ends every connection.
public sealed class RefusedPortTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_open_reaches_the_server_also_when_the_system_refuses_a_port_once(bool remembered)
    {
        using var end = await EndOfPorts.HoldAsync();
        await using var listener = new EndingListener(LoopbackAddresses.Next());

        await end.PassAsync(listener, () => OpenAsync(new NpgsqlConnectionStringBuilder { Host = $"{listener.EndPoint}" }), remembered);
    }

    // The driver takes a host that failed for offline and passes it over for a while, also when only a port was refused: the
    // primary would be the one server not asked.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_open_reaches_the_first_of_two_servers_also_when_the_system_refuses_a_port_once(bool remembered)
    {
        using var end = await EndOfPorts.HoldAsync();
        await using var first = new EndingListener(LoopbackAddresses.Next());
        await using var second = new EndingListener(LoopbackAddresses.Next());
        var attempts = 0;

        // Another string for each attempt: by it the driver remembers the hosts of the one before.
        await end.PassAsync(first, () => OpenAsync(new NpgsqlConnectionStringBuilder
        {
            Host = $"{first.EndPoint},{second.EndPoint}",
            TargetSessionAttributes = "primary",
            ApplicationName = $"attempt {++attempts}",
        }), remembered);
    }

    // One connect to a host for each time the driver asks it: it does not try again without encryption.
    private static async Task<Exception> OpenAsync(NpgsqlConnectionStringBuilder settings)
    {
        settings.Username = "test";
        settings.SslMode = SslMode.Disable;
        settings.GssEncryptionMode = GssEncryptionMode.Disable;
        var provider = new LatticePostgreSqlProvider(settings.ConnectionString, "inventory");
        return await Assert.ThrowsAsync<LatticeException>(() =>
            provider.OpenAsync(new byte[] { 1 }, AnyCatalog.Accepted, 0, CancellationToken.None).AsTask());
    }
}
