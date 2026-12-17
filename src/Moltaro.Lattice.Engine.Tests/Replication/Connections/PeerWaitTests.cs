using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// The wait of a master for its child while the child has to send nothing, at its turn and while a piece of its
// request waits for memory (FrameConnection.WaitForPeerAsync): a byte or the end of the connection means that the
// child has left (docs/design/milestone-1-engine-contract.md, "A connection on the master"), so the wait ends on
// those and on nothing else. A receive of no bytes alone may end on Linux with nothing to read, most often just
// after a stream of segments was read, so each round reads such a stream first and gives the wait time to end early.
public sealed class PeerWaitTests
{
    private const int Rounds = 20;

    private const int Stream = 64 * 1024;

    private const int Segment = 4 * 1024;

    private static readonly TimeSpan Early = TimeSpan.FromMilliseconds(10);

    public enum PeerActEnum
    {
        Byte,
        End,
        Reset,
    }

    [Theory]
    [InlineData(PeerActEnum.Byte)]
    [InlineData(PeerActEnum.End)]
    [InlineData(PeerActEnum.Reset)]
    public async Task A_wait_for_the_peer_ends_only_once_the_peer_sends_a_byte_or_ends_the_connection(PeerActEnum act)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);

        for (var round = 0; round < Rounds; round++)
        {
            using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint).WaitAsync(Bound);
            using var socket = await listener.AcceptSocketAsync().WaitAsync(Bound);
            var connection = new FrameConnection(socket, new MemoryBudget(), sendDeadline: null, beforeMasterSend: null, checkDelivery: null);
            await ReadStreamAsync(peer, socket);

            using var stop = new CancellationTokenSource();
            var waiting = connection.WaitForPeerAsync(stop.Token);
            await Task.Delay(Early);
            Assert.False(waiting.IsCompleted, $"In round {round} the wait for the peer ended while the peer had sent nothing and was connected.");

            await ActAsync(peer, act);
            if (act == PeerActEnum.Reset)
            {
                // A reset may end the wait with the failure of the socket.
                await Task.WhenAny(waiting).WaitAsync(Bound);
            }
            else
            {
                await waiting.WaitAsync(Bound);
                Assert.Equal(act == PeerActEnum.Byte, connection.HoldsUnreceived);
            }
        }
    }

    // The peer sends a stream in segments and the socket reads all of it.
    private static async Task ReadStreamAsync(Socket peer, Socket socket)
    {
        var segment = new byte[Segment];
        var sending = Task.Run(async () =>
        {
            for (var sent = 0; sent < Stream; sent += Segment)
            {
                await peer.SendAsync(segment, SocketFlags.None);
            }
        });
        var buffer = new byte[Stream];
        var received = 0;

        while (received < Stream)
        {
            received += await socket.ReceiveAsync(buffer.AsMemory(received), SocketFlags.None).AsTask().WaitAsync(Bound);
        }

        await sending.WaitAsync(Bound);
    }

    private static async Task ActAsync(Socket peer, PeerActEnum act)
    {
        switch (act)
        {
            case PeerActEnum.Byte:
                await peer.SendAsync(new byte[] { 1 }, SocketFlags.None);
                break;
            case PeerActEnum.End:
                peer.Shutdown(SocketShutdown.Send);
                break;
            default:
                peer.LingerState = new LingerOption(true, 0);
                peer.Close();
                break;
        }
    }
}
