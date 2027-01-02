using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Opening;

// A Durable master accepts children before its open has ended, so the write of one can fault it there.
public sealed class FaultBeforeReadyTests
{
    [Fact]
    public async Task A_master_that_the_write_of_a_child_faults_before_its_open_has_ended_lets_its_store_go_without_a_close()
    {
        using var ready = new HeldEngineCallback();
        using var port = new ClosedPort();
        var store = new ControlledProvider();
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceProvider = store,
            ListenUri = port.Address,
            OpenTimeout = Bound,
        }, new EngineTestInputs { Listener = port.Socket, BeforeMasterReady = ready.Hold, DisableBackgroundMaintenance = true });
        var opening = OwnThread.Run(() => master.OpenAsync());
        await ready.ReachedAsync(opening);
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(port.Address), new EngineTestInputs());
        store.Confirming = _ => Task.FromResult(false);
        store.Committed = () => throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The answer was lost.");

        await ErrorAsync(Returning.InsertAsync(child, 1), LatticeErrorEnum.IndeterminateOutcome);
        ready.Release();
        await opening.WaitAsync(Bound);

        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        await Eventually.HoldsAsync(() => store.Released, "The Faulted master did not let its store go.");
        Assert.Equal(1, store.CloseCalls);
    }
}
