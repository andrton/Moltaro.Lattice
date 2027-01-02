using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// A child that asks for the status of a write while its Durable master is not Ready learns that it is Unknown, and the
// question costs it nothing else: its connection stands, with every reply it waits for.
public sealed class StatusOfAMasterThatIsNotReadyTests
{
    [Fact]
    public async Task A_child_that_asks_a_Faulted_master_for_a_status_is_told_Unknown_and_still_hears_the_reply_of_its_write()
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.ReplacedMaster);
        var first = await Returning.InsertAsync(nodes.Child, 1);
        var writing = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 1));
        await nodes.Faulting.FaultAsync(id: 2);

        var status = await nodes.Child.GetOperationStatusAsync(first.OperationId).AsTask().WaitAsync(Bound);

        Assert.Equal(LatticeOperationStateEnum.Unknown, status.State);
        nodes.LetTheReplyGo();
        await ErrorAsync(writing, LatticeErrorEnum.DuplicateKey);
        await nodes.ExpectToldOfTheEndLastAsync();
    }

    // The master accepts children before its open has ended.
    [Fact]
    public async Task A_child_that_asks_a_master_that_still_opens_for_a_status_is_told_Unknown_and_learns_it_once_the_master_is_Ready()
    {
        using var port = new ClosedPort();
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        using var ready = new HeldEngineCallback();
        var opening = OwnThread.Run(() => faulting.OpenAsync(new EngineTestInputs
        {
            Time = TimeProvider.System,
            OperationTime = faulting.Operations,
            LeadershipTime = faulting.Leadership,
            Listener = port.Socket,
            BeforeMasterReady = ready.Hold,
            DisableBackgroundMaintenance = true,
        }, port.Address));
        await ready.ReachedAsync(opening);
        await using var link = FrameRelay.Start(port.Address);
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address), new EngineTestInputs());
        var first = await Returning.InsertAsync(child, 1).WaitAsync(Bound);

        var status = await child.GetOperationStatusAsync(first.OperationId).AsTask().WaitAsync(Bound);

        Assert.Equal(LatticeOperationStateEnum.Unknown, status.State);
        Assert.Equal(2, link.FromMaster.Count(frame => frame.Kind == FrameKindEnum.WriteReply));
        ready.Release();
        await opening.WaitAsync(Bound);
        status = await child.GetOperationStatusAsync(first.OperationId).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
    }
}
