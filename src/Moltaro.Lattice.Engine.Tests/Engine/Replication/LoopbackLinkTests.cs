using System.Net;
using System.Net.Sockets;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// A child that connects to a link again must not reach another listener that took a freed port: the link
// keeps its port after its one connection has ended, and resets every later attempt.
public sealed class LoopbackLinkTests
{
    [Fact]
    public async Task A_link_keeps_its_port_after_its_connection_ended_and_resets_every_later_attempt()
    {
        var master = new TcpListener(IPAddress.Loopback, 0);
        master.Start();
        try
        {
            var masterPort = ((IPEndPoint)master.LocalEndpoint).Port;
            await using var link = new LoopbackLink(new Uri($"lattice://127.0.0.1:{masterPort}"), LoopbackLink.CopyAsync);
            var port = link.Address.Port;

            using (var first = Connect())
            {
                await first.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Bound);
                using var passed = await master.AcceptSocketAsync().WaitAsync(Bound);
            }

            // The reset can reach the attempt before its connect completes (Linux) or after it (Windows).
            using var later = Connect();
            var reset = await Record.ExceptionAsync(async () =>
            {
                await later.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Bound);
                await later.ReceiveAsync(new byte[1], SocketFlags.None).WaitAsync(Bound);
            });
            Assert.Equal(SocketError.ConnectionReset, Assert.IsType<SocketException>(reset).SocketErrorCode);

            var taking = Record.Exception(() =>
            {
                var other = new TcpListener(IPAddress.Loopback, port);
                other.Start();
                other.Stop();
            });
            Assert.Equal(SocketError.AddressAlreadyInUse, Assert.IsType<SocketException>(taking).SocketErrorCode);
        }
        finally
        {
            master.Stop();
        }
    }

    private static Socket Connect() => new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
}
