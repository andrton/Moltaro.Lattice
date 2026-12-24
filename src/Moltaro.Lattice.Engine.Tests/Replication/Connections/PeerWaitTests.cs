using System.Net.Sockets;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// The wait of a master for its child while the child has to send nothing, at its turn and while a load waits for memory
// (FrameConnection.WaitForPeerAsync): a byte or the end of the connection means that the child has left
// (docs/design/milestone-1-engine-contract.md, "A connection on the master"), so the wait ends on those and on nothing
// else. A receive of no bytes alone may end on Linux with nothing to read, most often just after a stream of segments
// was read, so each round reads such a stream first and gives the wait time to end early.
public sealed class PeerWaitTests
{
    private const int Rounds = 20;

    private const int Stream = 64 * 1024;

    private const int Segment = 4 * 1024;

    private static readonly TimeSpan Early = TimeSpan.FromMilliseconds(10);

    [Theory]
    [InlineData(PeerActEnum.Byte)]
    [InlineData(PeerActEnum.End)]
    [InlineData(PeerActEnum.Reset)]
    public async Task A_wait_for_the_peer_ends_only_once_the_peer_sends_a_byte_or_ends_the_connection(PeerActEnum act)
    {
        for (var round = 0; round < Rounds; round++)
        {
            using var peer = await ConnectedPeer.ConnectAsync();
            await ReadStreamAsync(peer);

            using var stop = new CancellationTokenSource();
            var waiting = peer.Connection.WaitForPeerAsync(stop.Token);
            await Task.Delay(Early);
            Assert.False(waiting.IsCompleted, $"In round {round} the wait for the peer ended while the peer had sent nothing and was connected.");

            await peer.ActAsync(act);
            if (act == PeerActEnum.Reset)
            {
                // A reset may end the wait with the failure of the socket.
                await Task.WhenAny(waiting).WaitAsync(Bound);
            }
            else
            {
                await waiting.WaitAsync(Bound);
                Assert.Equal(act == PeerActEnum.Byte ? 1 : 0, await ReceiveAsync(peer, new byte[2]));
            }
        }
    }

    [Fact]
    public async Task A_wait_for_the_peer_that_its_token_ends_leaves_the_next_byte_to_the_reading()
    {
        using var peer = await ConnectedPeer.ConnectAsync();
        using var stop = new CancellationTokenSource();
        var waiting = peer.Connection.WaitForPeerAsync(stop.Token);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));

        await peer.ActAsync(PeerActEnum.Byte);
        Assert.Equal(1, await ReceiveAsync(peer, new byte[2]));
    }

    // The peer sends a stream in segments and the socket reads all of it.
    private static async Task ReadStreamAsync(ConnectedPeer peer)
    {
        var segment = new byte[Segment];
        var sending = Task.Run(async () =>
        {
            for (var sent = 0; sent < Stream; sent += Segment)
            {
                await peer.SendAsync(segment);
            }
        });
        var buffer = new byte[Stream];
        var received = 0;

        while (received < Stream)
        {
            received += await ReceiveAsync(peer, buffer.AsMemory(received));
        }

        await sending.WaitAsync(Bound);
    }

    private static Task<int> ReceiveAsync(ConnectedPeer peer, Memory<byte> buffer) =>
        peer.Socket.ReceiveAsync(buffer, SocketFlags.None).AsTask().WaitAsync(Bound);
}
