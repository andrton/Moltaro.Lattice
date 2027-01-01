using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// What a child shows and serves once its master is Faulted and nobody closes it (docs/guide/replication.md).
public sealed class ChildOfAFaultedMasterTests
{
    // The first change is on its way to the child when the master faults, and the second behind it in the tail of the master.
    [Theory]
    [InlineData(nameof(FaultKindEnum.SilentStore))]
    [InlineData(nameof(FaultKindEnum.ReplacedMaster))]
    [InlineData(nameof(FaultKindEnum.FailedPublication))]
    public async Task A_child_of_a_Faulted_master_holds_every_change_published_before_the_fault_reads_on_and_shows_that_its_master_has_ended(string kind)
    {
        await using var faulting = new FaultingMaster(Enum.Parse<FaultKindEnum>(kind));
        using var sending = new HeldMasterSend(FrameKindEnum.Transaction);
        var master = await faulting.OpenAsync(new EngineTestInputs
        {
            Time = TimeProvider.System,
            OperationTime = faulting.Operations,
            LeadershipTime = faulting.Leadership,
            BeforeMasterSend = sending.WaitAsync,
            DisableBackgroundMaintenance = true,
        });

        // The master gives no sign of life while its send is held.
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(master.ListenUri!),
            new EngineTestInputs { Time = TimeProvider.System, SilenceTime = new StillTime() });
        await Returning.InsertAsync(master, 1);
        await sending.EnteredAsync();
        var last = await Returning.InsertAsync(master, 2);

        await faulting.FaultAsync(id: 3);
        Assert.Empty(Returning.KeysOf(child));
        sending.Dispose();

        await Returning.AwayAsync(child, LatticeStatusReasonEnum.MasterClosed);
        Assert.Equal(last.Position, child.Position);
        Assert.Equal([1, 2], Returning.KeysOf(child));
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
    }
}
