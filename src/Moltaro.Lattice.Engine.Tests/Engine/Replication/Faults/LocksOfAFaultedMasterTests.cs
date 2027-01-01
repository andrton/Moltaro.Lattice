using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// A lock that an application holds or waits for through a child ends with the fault of the master, not first with its close
// (docs/guide/advisory-locks.md). The master gives its children longer than the bound of the tests, so what ends here did not
// end because its time was up.
public sealed class LocksOfAFaultedMasterTests
{
    [Fact]
    public async Task The_holder_of_a_lock_on_a_child_is_told_that_it_is_lost_once_the_master_has_faulted_and_nobody_closes_it()
    {
        await using var master = await Returning.OpenMasterAsync();
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var held = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var lost = held.LockLostToken;

        await MasterFault.FaultAsync(master, id: 1);

        await Eventually.HoldsAsync(() => lost.IsCancellationRequested,
            () => $"The master is {master.State} and its child does not tell the holder of its lock: {Returning.Describe(child)}.");
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        await held.DisposeAsync().AsTask().WaitAsync(Bound);
    }

    [Fact]
    public async Task A_lock_that_waits_on_a_child_ends_Unavailable_once_the_master_has_faulted_and_nobody_closes_it()
    {
        var operations = new ControlledTime();
        await using var master = await Returning.OpenMasterAsync(new EngineTestInputs { OperationTime = operations });
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, Returning.ReturningByItself());
        var held = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var waiting = await QueueAsync(child, operations);

        await MasterFault.FaultAsync(master, id: 1);

        await ErrorAsync(waiting, LatticeErrorEnum.Unavailable);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        await held.DisposeAsync().AsTask().WaitAsync(Bound);
    }
}
