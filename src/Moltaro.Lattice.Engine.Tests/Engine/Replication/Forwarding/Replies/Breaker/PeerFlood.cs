using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.Breaker;

// The requests a hand-made peer of ReplyNodes floods its master with, each whole in one frame, and the wait until the
// master takes no more of them.
internal static class PeerFlood
{
    private const int PerSend = 1024;

    // Sends the requests with the correlation ids 1 to count, many in one send, until all are sent or the connection ends.
    public static async Task SendAsync(LoadedPeer peer, int count, Func<ulong, ulong, WireFrame> request)
    {
        try
        {
            for (var sent = 0; sent < count; sent += PerSend)
            {
                var bytes = new List<byte>();
                var sequence = peer.Peer.NextStreamSequence;
                var frames = Math.Min(PerSend, count - sent);
                for (var index = 0; index < frames; index++)
                {
                    bytes.AddRange(request((ulong)(sent + index + 1), sequence + (ulong)index).Bytes);
                }

                await peer.Peer.SendBytesAsync(bytes.ToArray(), frames);
            }
        }
        catch (Exception exception) when (exception is SocketException or IOException or ObjectDisposedException)
        {
            // The connection ended.
        }
    }

    // Until the master has taken the count of requests, or its reading pauses and it takes none at ten looks in a row;
    // the count it has taken then.
    public static async Task<int> SettledAsync(ReplyNodes nodes, int taken, int count)
    {
        var accepted = 0;
        var looks = 0;
        await new FloodWatch(nodes, taken).HoldsAsync(() =>
        {
            var before = accepted;
            accepted = nodes.Accepted - taken;
            looks = nodes.Paused && accepted == before ? looks + 1 : 0;
            return looks == 10 || accepted == count;
        }, "The master neither paused its reading nor took every request.");

        return accepted;
    }

    // A request with the body given, under an operation ID of its own.
    public static WireFrame Fresh(LoadedPeer peer, byte[] body, ulong id, ulong sequence) =>
        peer.RequestFrames(id, body, firstSequence: sequence).Single();

    // The request of the frame again, its operation ID the same, under the correlation id given.
    public static WireFrame Repeat(WireFrame first, ulong id, ulong sequence) =>
        ForwardPayload.Frames(ForwardPayload.WriteRequest, id, sequence, first.Payload.AsSpan(sizeof(ulong))).Single();
}
