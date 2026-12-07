using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;

// The public state during a fault: Faulted from the moment the instance marks the fault, on a master and on
// a child alike and also before the instance is Ready, and Closed over it. The tests of the maintenance
// state it at the fault of a Ready instance (MaintenanceAdmissionTests, MaintenanceLifetimeTests), and the
// tests of a read with a session state Closed over it (SessionReadAdmissionTests); this one states it before
// Ready. A link holds the load of a child (HeldLink) until the test has armed the publication of the next
// root of the load to fail, and the fault is held before the instance finishes it (EngineTestInputs,
// BeforeFaultNotification).
public sealed class PublicStatePrecedenceTests
{
    [Fact(Skip = InstanceLifecycle.NotBuilt)]
    public async Task A_child_that_faults_while_it_loads_is_Faulted_from_the_moment_it_marks_the_fault()
    {
        using var notification = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertBeyondALinkAsync(master);
        await using var link = HeldLink.Start(master.ListenUri!);
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(link.Address, ReplicationNodes.BeyondTheBound),
            new EngineTestInputs { BeforeFaultNotification = notification.Hold });
        var opening = child.OpenAsync().AsTask();

        try
        {
            await link.HeldAsync();
            await Eventually.HoldsAsync(() => child.Parts is not null, "The child did not begin to load the database of its master.");
            child.Parts!.Publisher.ArmPublicationSwitch(PublicationPointEnum.BeforePosition,
                () => throw new InvalidOperationException("The test failed the publication of a root of the load."));

            link.Release();
            await notification.ReachedAsync(opening);

            Assert.Equal(LatticeDatabaseStateEnum.Faulted, child.State);
        }
        finally
        {
            notification.Release();
            link.Release();
            await Record.ExceptionAsync(() => opening.WaitAsync(Bound));
        }
    }
}
