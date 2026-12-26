using System.Buffers;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// Whether a child whose master told it that it needs a load does load again, and what a test expects of it then.
internal static class ReloadsOf
{
    private const string Stays = "The child does not load its database again: after its master had told it that it needs a load, it asked once more to go on from its position.";

    // What the child said of itself on the connection.
    public static HelloBody HelloOf(LinkPass pass) => FrameCodec.ReadHelloBody(new ReadOnlySequence<byte>(pass.FromChild[0].Payload));

    // A child that stays as it is goes on asking, so its last two connections show it.
    public static void FailIfItStays(ReturningLink link)
    {
        var passes = link.Passes;
        if (passes.Count > 1 && passes[^1].FromChild.Count > 0 && HelloOf(passes[^1]).HoldsDatabase)
        {
            Assert.False(NeedsALoad(passes[^2]), Stays);
        }
    }

    // The connection after the one that was refused is that of a child that holds nothing.
    public static async Task LoadsAgainAsync(ReturningLink link, int refusedPass)
    {
        var next = await link.PassAsync(refusedPass + 1);
        await Eventually.HoldsAsync(() => next.FromChild.Count > 0, "The child did not introduce itself.");
        Assert.False(HelloOf(next).HoldsDatabase, Stays);
    }

    // The child was told that it needs a load, has loaded again and follows its master at the position.
    public static async Task ExpectAsync(EngineDatabase child, ReturningLink link, LatticePosition position)
    {
        await Eventually.HoldsAsync(() =>
        {
            FailIfItStays(link);
            return Returning.FollowsAt(child, position);
        }, () => $"The child has not loaded again and does not follow its master at {position}: {Returning.Describe(child)}.");
        Assert.Contains(link.Passes, NeedsALoad);
        Assert.False(HelloOf(link.Passes[^1]).HoldsDatabase, Stays);
    }

    // The master refused the child for what a load mends: its schema, its format or its role a load does not mend.
    private static bool NeedsALoad(LinkPass pass) => pass.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Refuse
        && FrameCodec.ReadRefuseBody(new ReadOnlySequence<byte>(frame.Payload)) is RefuseReasonEnum.Database or RefuseReasonEnum.History or RefuseReasonEnum.Position);
}
