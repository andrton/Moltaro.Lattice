using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Memory;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// EngineCounters.ActiveCaptures counts the captures a master has registered and not ended
// (docs/design/milestone-1-engine-contract.md, "Replication transport and initial loading"): one for each
// child from the hold that takes its start position until its load has ended. A master with no child
// loading has none; while two children are held in the middle of their loads (HeldLink) it has two — the
// capture of a child is registered before the child is sent its HelloReply, so a child that is Loading has
// its capture —; once both are Ready it has none again. The engine does not limit the number of captures
// yet.
public sealed class ActiveCapturesTests
{
    // The room left holds the frame buffers of a connection but not the rest of its load, which it reserves
    // with them at its turn (Turns.LoadMemoryWaitTests): the connection takes its turn charged nothing, waits
    // for the memory of its load without a capture, and the master ends it at its OpenTimeout on its clock
    // of delivery.
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task A_master_that_cannot_reserve_the_memory_of_a_load_ends_the_connection_with_no_capture_and_keeps_no_later_writes()
    {
        var time = new ControlledTime();
        var openTimeout = TimeSpan.FromMinutes(10);
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            Schema = PieceSchema.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            ListenUri = MasterAndChild.Loopback,
            MemoryLimit = 8L * InstanceBudget.Segment,
            OpenTimeout = openTimeout,
        }, new EngineTestInputs
        {
            Allocator = new CountingNativeAllocator(),
            DeliveryTime = time,
            DisableBackgroundMaintenance = true,
        });
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        var baseline = master.Budget.Charged;
        var handshake = await Handshake.RecordAsync(master);
        await Eventually.HoldsAsync(() => master.Budget.Charged == baseline && master.InspectHeld().DeliveryCapacityBytes == 0,
            "The child that supplied the Hello is still connected.");

        var frames = RuntimeLayout.ArrayBytes(typeof(byte), 2 * Protocol.MaxFrame)
            + RuntimeLayout.ArrayBytes(typeof(byte), Protocol.AppliedAndMaxFrame);
        using (HeldInventory.LeaveAbout(master, frames, out _))
        {
            var holding = master.Budget.Charged;
            var arms = time.ArmCount;
            using var peer = await Peer.ConnectAsync(master.ListenUri!);
            await peer.SendAsync(handshake.Hello);
            await Eventually.HoldsAsync(() => master.LoadTurns!.Held == 1 && time.ArmCount > arms,
                "The connection did not take its turn and wait for the memory of its load.");
            Assert.Equal(holding, master.Budget.Charged);
            Assert.Equal(0, master.Counters.ActiveCaptures);

            time.Advance(openTimeout);
            time.DeliverDueTimers();
            Assert.Empty(await peer.ReceiveUntilTheEndAsync());
            await Eventually.HoldsAsync(() => master.Budget.Charged == holding && master.Counters.ActiveCaptures == 0 && master.LoadTurns!.Held == 0,
                "The ended connection still holds its turn, its buffers or a capture.");
        }

        await ExpectNoDeliveryAsync();
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        await ExpectNoDeliveryAsync();

        async Task ExpectNoDeliveryAsync()
        {
            var counters = master.Counters;
            Assert.Equal(0, counters.ActiveCaptures);
            Assert.Equal(0, counters.PendingDeliveryBytes);
            Assert.Equal(0, master.InspectHeld().DeliveryCapacityBytes);
            Assert.Equal(0, await MaintenanceStep.RunAfterAdmissionAsync(master, parts => parts.Delivery.CursorCount));
        }
    }

    [Fact]
    public async Task Master_counts_a_capture_for_each_child_in_the_middle_of_its_load_and_none_once_they_are_ready()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertBeyondALinkAsync(master);

        Assert.Equal(0, master.Counters.ActiveCaptures);

        await using var firstLink = HeldLink.Start(master.ListenUri!);
        await using var secondLink = HeldLink.Start(master.ListenUri!);
        await using var first = (EngineDatabase)LatticeDatabase.Create(ReplicationNodes.ChildOptions(firstLink.Address, ReplicationNodes.BeyondTheBound));
        await using var second = (EngineDatabase)LatticeDatabase.Create(ReplicationNodes.ChildOptions(secondLink.Address, ReplicationNodes.BeyondTheBound));
        var openings = new[] { first.OpenAsync().AsTask(), second.OpenAsync().AsTask() };

        await firstLink.HeldAsync();
        await secondLink.HeldAsync();
        await MasterAndChild.EventuallyAsync(() => first.State == LatticeDatabaseStateEnum.Loading && second.State == LatticeDatabaseStateEnum.Loading);

        Assert.Equal(2, master.Counters.ActiveCaptures);

        firstLink.Release();
        secondLink.Release();
        await Task.WhenAll(openings).WaitAsync(Bound);

        await Eventually.HoldsAsync(() => master.Counters.ActiveCaptures == 0, "The master still counts a capture of a child that has loaded.");
    }
}
