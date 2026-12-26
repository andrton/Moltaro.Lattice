using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The reload of a child behind a link of its own, for the tests whose masters are not those of ReloadingNodes.
internal static class ReloadsOf
{
    // The connection after the one that was refused is that of a child that holds nothing.
    public static async Task LoadsAgainAsync(ReturningLink link, int refusedPass)
    {
        var next = await link.PassAsync(refusedPass + 1);
        await Eventually.HoldsAsync(() => next.FromChild.Count > 0, "The child did not introduce itself.");
        Assert.False(ReloadingNodes.HelloOf(next).HoldsDatabase,
            "The child does not load its database again: after its master had told it that it needs a load, it asked once more to go on from its position.");
    }

    // The child, refused on its second connection, has loaded again and follows its master at the position.
    public static async Task ExpectAsync(EngineDatabase child, ReturningLink link, LatticePosition position)
    {
        await LoadsAgainAsync(link, refusedPass: 2);
        await BackAsync(child, link, pass: 3);
        await Eventually.AtAsync(child, position);
    }
}
