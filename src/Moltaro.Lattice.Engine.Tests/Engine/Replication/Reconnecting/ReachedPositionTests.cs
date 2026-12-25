using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A position the child has published stays reached without its master (docs/design/write-path.md, "Waiting for a published
// position").
public sealed class ReachedPositionTests
{
    // The connection is lost after the publication that reaches the wait and before the wait is woken.
    [Fact]
    public async Task Position_reached_before_the_loss_of_the_master_is_reached_after_it()
    {
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var reached = Ahead(master.Position, 1);
        var registered = child.WaitForPositionAsync(reached, ReplicationNodes.BeyondTheBound).AsTask();
        using var publication = HeldPublication.Arm(child, PublicationPointEnum.AfterPosition);
        await InsertAsync(master, 1);
        await publication.ReachedAsync();

        link.Cut(refusing: true);
        publication.Release();

        await registered.WaitAsync(Bound);
        await AwayAsync(child, LatticeStatusReasonEnum.ConnectionLost);
        Assert.True(child.WaitForPositionAsync(reached, ReplicationNodes.BeyondTheBound).IsCompletedSuccessfully);
    }
}
