using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Constants;

// The leaderships of a store are held for as long as a node is open, so its headroom holds their bytes: 16 for each, on a
// Durable master and on its child (docs/design/storage-and-maintenance.md, the memory budget).
public sealed class LeadershipHeadroomTests
{
    [Fact]
    public async Task The_headroom_of_a_master_and_of_its_child_holds_the_bytes_of_the_leaderships_of_the_store()
    {
        var two = await HeadroomsAsync(leaderships: 2);
        var longest = await HeadroomsAsync(LongestLine);

        const long more = 16 * (LongestLine - 2);
        Assert.Equal((two.Master + more, two.Child + more), longest);
    }

    // The headrooms of a master that opens a store as the last of the leaderships given, and of a child of it.
    private static async Task<(long Master, long Child)> HeadroomsAsync(int leaderships)
    {
        var (store, _) = await LedByAsync(leaderships - 1);
        await using var master = await OpenMasterAsync(store);
        await using var child = await OpenChildAsync(master);
        Assert.Equal(leaderships, store.HeadAtOpen.Leaderships.Length);

        return (master.InspectHeld().Headroom, child.InspectHeld().Headroom);
    }
}
