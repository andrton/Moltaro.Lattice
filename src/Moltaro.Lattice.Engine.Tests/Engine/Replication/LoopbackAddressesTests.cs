using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// Every socket of a test that listens has an address no other one of the run has or had (LoopbackAddresses).
public sealed class LoopbackAddressesTests
{
    [Fact]
    public async Task No_address_comes_twice_also_when_several_tests_ask_at_a_time()
    {
        var given = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Enumerable.Range(0, 200).Select(_ => LoopbackAddresses.Next()).ToArray())));

        var addresses = given.SelectMany(addresses => addresses).ToArray();
        Assert.Equal(800, addresses.Distinct().Count());
        Assert.All(addresses, address => Assert.True(IPAddress.IsLoopback(address) && !address.Equals(IPAddress.Loopback), $"{address} is not an address of a test."));
    }

    // The system refuses the claim of a block to a second socket, whichever process has the first.
    [Fact]
    public void A_block_is_claimed_once_at_a_time_so_two_processes_never_share_an_address()
    {
        using var first = LoopbackBlock.Claim();
        using var second = LoopbackBlock.Claim();

        Assert.NotEqual(BlockOf(LoopbackAddresses.Next()), BlockOf(first.Next()));
        Assert.NotEqual(BlockOf(LoopbackAddresses.Next()), BlockOf(second.Next()));
        Assert.NotEqual(BlockOf(first.Next()), BlockOf(second.Next()));
    }

    [Fact]
    public void A_block_gives_each_of_its_addresses_once_and_then_refuses()
    {
        using var block = LoopbackBlock.Claim();

        var addresses = Enumerable.Range(0, 65_023).Select(_ => block.Next()).ToHashSet();

        Assert.Equal(65_023, addresses.Count);
        Assert.DoesNotContain(addresses, address => address.GetAddressBytes()[3] is 0 or 255);
        Assert.Throws<InvalidOperationException>(block.Next);
    }

    // What makes an address of its own safe: one port is free at one address while a stranger listens with it at another.
    [Fact]
    public async Task A_port_freed_at_an_address_of_its_own_leads_to_nobody_while_a_stranger_has_it_elsewhere()
    {
        using var freed = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(freed.Start);
        var address = (IPEndPoint)freed.LocalEndpoint;
        freed.Stop();
        using var stranger = new TcpListener(LoopbackAddresses.Next(), address.Port);
        stranger.Start();

        using var late = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var refusal = await Assert.ThrowsAsync<SocketException>(() => SystemPort.AskAsync(() => late.ConnectAsync(address)).WaitAsync(Bound));

        Assert.Equal(SocketError.ConnectionRefused, refusal.SocketErrorCode);
    }

    private static byte BlockOf(IPAddress address) => address.GetAddressBytes()[1];
}
