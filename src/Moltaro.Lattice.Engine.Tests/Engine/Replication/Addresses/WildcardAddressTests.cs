using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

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
        Assert.SkipUnless(wildcard == "0.0.0.0" || IPv6Loopback.Exists, IPv6Loopback.Missing);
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

    // A child given that address would reach the other program and not the master.
    [Theory]
    [InlineData("0.0.0.0", "127.0.0.1")]
    [InlineData("::", "127.0.0.1")]
    [InlineData("::", "0.0.0.0")]
    public async Task A_port_another_program_has_at_an_address_of_the_wildcard_fails_the_open_and_leaves_nothing_bound(string wildcard, string taken)
    {
        var listened = IPAddress.Parse(wildcard);
        Assert.SkipUnless(listened.AddressFamily == AddressFamily.InterNetwork || IPv6Loopback.Exists, IPv6Loopback.Missing);
        using var other = new TcpListener(IPAddress.Parse(taken), 0);
        SystemPort.Ask(other.Start);
        var port = ((IPEndPoint)other.LocalEndpoint).Port;
        var allocator = new CountingNativeAllocator();
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = new UriBuilder("lattice", wildcard, port).Uri,
        }, new EngineTestInputs { Allocator = allocator });

        var failure = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync().AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        Assert.Contains($"cannot listen at {wildcard}:", failure.Message, StringComparison.Ordinal);
        allocator.ExpectEverythingReturned();

        // A socket the master left at the wildcard would have the port at this address as well.
        other.Stop();
        using var free = new TcpListener(LoopbackAddresses.Next(), port);
        free.Start();
    }
}
