using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// A child made by hand (Peer) that has everything its master has and has said so: from then on it does nothing unless the
// test says so, and nothing but the end of its master counts time against it.
internal static class SettledPeer
{
    public static async Task<Peer> ConnectAsync(EngineDatabase master)
    {
        var handshake = await Handshake.RecordSettledAsync(master);
        var child = await Peer.ConnectAsync(master.ListenUri!);
        await child.SendAsync(handshake.Hello);
        await child.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
        await child.SendAppliedAsync(master.Position.Sequence);
        await Acknowledged.FirstAsync(master);
        return child;
    }
}
