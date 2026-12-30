using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// A link passes one connection of its child and lets it reach nobody afterwards: it keeps its port until it ends, and
// resets every later attempt.
public sealed class LoopbackLinkTests
{
    [Fact]
    public async Task A_link_keeps_its_port_after_its_connection_ended_and_resets_every_later_attempt()
    {
        var master = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(master.Start);
        try
        {
            await using var link = new LoopbackLink(AddressOf(master), LoopbackLink.CopyAsync);
            var address = IPAddress.Parse(link.Address.Host);
            var port = link.Address.Port;

            using (var first = Connect())
            {
                await SystemPort.AskAsync(() => first.ConnectAsync(address, port)).WaitAsync(Bound);
                using var passed = await master.AcceptSocketAsync().WaitAsync(Bound);
            }

            // The reset can reach the attempt before its connect completes (Linux) or after it (Windows).
            using var later = Connect();
            var reset = await Record.ExceptionAsync(async () =>
            {
                await SystemPort.AskAsync(() => later.ConnectAsync(address, port)).WaitAsync(Bound);
                await later.ReceiveAsync(new byte[1], SocketFlags.None).WaitAsync(Bound);
            });
            Assert.Equal(SocketError.ConnectionReset, Assert.IsType<SocketException>(reset).SocketErrorCode);

            var taking = Record.Exception(() =>
            {
                var other = new TcpListener(address, port);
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

    // The two nodes see a connection that was lost and nothing of its cause, which is the computer the test runs on.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_link_the_system_refuses_the_buffers_of_a_copy_fails_with_that_error(bool toMaster)
    {
        var master = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(master.Start);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var link = toMaster
                ? new LoopbackLink(AddressOf(master), LoopbackLink.CopyAsync, Refused)
                : new LoopbackLink(AddressOf(master), Refused);
            using var child = Connect();
            await SystemPort.AskAsync(() => child.ConnectAsync(IPAddress.Parse(link.Address.Host), link.Address.Port)).WaitAsync(Bound);
            using var passed = await master.AcceptSocketAsync().WaitAsync(Bound);
            accepted.SetResult();

            // The link ends both connections by itself, before the test ends the link.
            await Assert.ThrowsAsync<SocketException>(() => child.ReceiveAsync(new byte[1], SocketFlags.None).WaitAsync(Bound));
            await Assert.ThrowsAsync<SocketException>(() => passed.ReceiveAsync(new byte[1], SocketFlags.None).WaitAsync(Bound));

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => link.DisposeAsync().AsTask().WaitAsync(Bound));
            Assert.Equal(SocketError.NoBufferSpaceAvailable, Assert.IsType<SocketException>(failure.InnerException).SocketErrorCode);
            Assert.StartsWith(toMaster ? "The link cannot copy to the master:" : "The link cannot copy to the child:", failure.Message);
            Assert.Contains("The socket error is NoBufferSpaceAvailable", failure.Message);
        }
        finally
        {
            master.Stop();
        }

        // Not before the test has its connection of the link: on Windows the accept fails when the link has reset that one already.
        async Task Refused(Socket from, Socket to, CancellationToken cancellationToken)
        {
            await accepted.Task.WaitAsync(Bound, cancellationToken);
            throw new SocketException((int)SocketError.NoBufferSpaceAvailable);
        }
    }

    private static Uri AddressOf(TcpListener master) => new($"lattice://{master.LocalEndpoint}");

    private static Socket Connect() => new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
}
