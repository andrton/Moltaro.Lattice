using System.Net.Sockets;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Addresses;

// A master given a wildcard listens at every address of its machine, for [::] of both families, and its ListenUri has
// the wildcard as given: it names no machine, so a child is given an address of the master's machine with that port
// (the remarks of LatticeDatabaseOptions.ListenUri).
public sealed class WildcardAddressTests
{
    [Theory]
    [InlineData("0.0.0.0", new[] { "127.0.0.1" })]
    [InlineData("[::]", new[] { "[::1]", "127.0.0.1" })]
    public async Task A_wildcard_is_reported_as_given_with_the_port_and_a_child_loads_through_each_loopback_address(string wildcard, string[] reached)
    {
        Assert.SkipUnless(wildcard == "0.0.0.0" || Socket.OSSupportsIPv6, "The system has no IPv6.");
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new Uri($"lattice://{wildcard}:0"));
        var address = master.ListenUri!;
        Assert.Equal(wildcard, address.Host);
        Assert.NotEqual(0, address.Port);

        foreach (var host in reached)
        {
            await using var child = await ReplicationNodes.OpenChildAsync(new Uri($"lattice://{host}:{address.Port}"));
            Assert.Equal(master.Position, child.Position);
        }
    }
}
