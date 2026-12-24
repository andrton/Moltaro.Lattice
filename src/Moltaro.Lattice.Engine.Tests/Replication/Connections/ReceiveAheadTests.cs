using System.Net.Sockets;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// What a master learns of its child while its reading pauses (FrameConnection.ReceiveAheadAsync;
// docs/design/milestone-1-engine-contract.md, "A pause of the reading"): the child has gone once a receive returns the
// end or fails with a reset, and only then. A child that has filled the room of the buffer is there.
public sealed class ReceiveAheadTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Only_an_end_that_comes_before_the_room_is_full_ends_a_receive_ahead_and_the_bytes_stay_in_their_order(int beyondTheRoom)
    {
        using var peer = await ConnectedPeer.ConnectAsync();
        var room = peer.Connection.ReceiveArray;
        var bytes = Bytes(room.Length + beyondTheRoom);
        var receiving = peer.Connection.ReceiveAheadAsync(CancellationToken.None);

        await peer.SendAsync(bytes);
        await peer.ActAsync(PeerActEnum.End);

        var ended = await receiving.WaitAsync(Bound);
        Assert.Equal(beyondTheRoom < 0, ended);
        var kept = Math.Min(bytes.Length, room.Length);
        Assert.Equal(bytes[..kept], room[..kept]);
        Assert.Equal(bytes.Length - kept, await ReceiveAsync(peer));
    }

    [Fact]
    public async Task A_reset_of_the_peer_fails_a_receive_ahead()
    {
        using var peer = await ConnectedPeer.ConnectAsync();
        var receiving = peer.Connection.ReceiveAheadAsync(CancellationToken.None);

        await peer.ActAsync(PeerActEnum.Reset);

        await Assert.ThrowsAsync<SocketException>(() => receiving.WaitAsync(Bound));
    }

    [Fact]
    public async Task A_receive_ahead_that_its_token_ends_goes_on_with_the_next_byte()
    {
        using var peer = await ConnectedPeer.ConnectAsync();
        var room = peer.Connection.ReceiveArray;
        var bytes = Bytes(room.Length);
        using var stop = new CancellationTokenSource();
        var stopped = peer.Connection.ReceiveAheadAsync(stop.Token);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.WaitAsync(Bound));

        await peer.SendAsync(bytes);
        Assert.False(await peer.Connection.ReceiveAheadAsync(CancellationToken.None).WaitAsync(Bound));
        Assert.Equal(bytes, room);
    }

    private static byte[] Bytes(int count) => [.. Enumerable.Range(1, count).Select(index => (byte)index)];

    // What the next receive of the socket returns, behind the room.
    private static Task<int> ReceiveAsync(ConnectedPeer peer) =>
        peer.Socket.ReceiveAsync(new byte[2], SocketFlags.None).WaitAsync(Bound);
}
