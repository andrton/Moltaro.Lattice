using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// A Faulted master leaves its port and its store although nobody closed it, so another one opens in its place.
public sealed class NextMasterAtTheAddressTests
{
    // The store holds a write whose answer was lost: the next master has it, and the child of the Faulted one does not.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_of_a_Faulted_master_that_nobody_closed_follows_the_next_master_at_its_address_and_loads_again_only_when_it_lacks_a_change(bool lacksAChange)
    {
        using var port = new ClosedPort();
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        var faulted = await faulting.OpenAsync(new EngineTestInputs
        {
            Time = TimeProvider.System,
            OperationTime = faulting.Operations,
            LeadershipTime = faulting.Leadership,
            Listener = port.Socket,
            DisableBackgroundMaintenance = true,
        }, port.Address);
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(port.Address), new EngineTestInputs());
        await Returning.FollowsAtAsync(child, (await Returning.InsertAsync(faulted, 1)).Position);

        if (lacksAChange)
        {
            faulting.FaultWithTheNextWrite();
            await ErrorAsync(Returning.InsertAsync(faulted, 2), LatticeErrorEnum.IndeterminateOutcome);
            await faulting.FaultedAsync();
        }
        else
        {
            await faulting.FaultAsync(id: 2);
        }

        await Returning.AwayAsync(child, LatticeStatusReasonEnum.MasterClosed);
        await Eventually.HoldsAsync(() => port.Socket.SafeHandle.IsClosed, "The Faulted master still listens at its address.");
        await faulting.StoreReleasedAsync();
        var loads = 0;
        await using var next = await OpenNextAsync(faulting, port.Address, () => Interlocked.Increment(ref loads));

        await Eventually.HoldsAsync(() => Returning.IsIn(child, LatticeConnectionStateEnum.Connected, LatticeStatusReasonEnum.None),
            () => $"The child does not follow the next master: {Returning.Describe(child)}.");
        Assert.Equal(lacksAChange ? [1, 2] : [1], Returning.KeysOf(child));
        Assert.Equal(lacksAChange ? 1 : 0, Volatile.Read(ref loads));
        await Returning.FollowsAtAsync(child, (await Returning.InsertAsync(next, 3)).Position);
        Assert.Equal(Returning.KeysOf(next), Returning.KeysOf(child));
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, faulted.State);
    }

    private static Task<EngineDatabase> OpenNextAsync(FaultingMaster faulted, Uri address, Action loading) =>
        ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = faulted.Store,
            ListenUri = address,
            OpenTimeout = Bound,
        }, new EngineTestInputs { BeforeChildLoadReservation = _ => loading(), DisableBackgroundMaintenance = true });
}
