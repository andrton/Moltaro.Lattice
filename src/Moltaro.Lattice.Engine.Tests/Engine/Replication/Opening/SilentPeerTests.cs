using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// Peers that connect to a master and never say who they are (docs/design/milestone-1-engine-contract.md, "A connection
// on the master"): the master ends each a third of its SlowPeerTimeout after the wait for its Hello began, on its clock
// of delivery, whatever its OpenTimeout, and serves its children meanwhile. HelloDeadlineTests states what a Hello that
// comes near that deadline meets.
public sealed class SilentPeerTests
{
    private const int Storm = 500;

    private static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(10);

    // The OpenTimeout lies far beyond the deadline, or is shorter than it and does not bound the wait.
    [Theory]
    [InlineData(null, 10, null)]
    [InlineData(45, 15, 5)]
    public async Task A_peer_that_sends_nothing_is_ended_a_third_of_the_SlowPeerTimeout_after_it_connected_and_a_child_opens_meanwhile(
        int? slowPeerSeconds, int deadlineSeconds, int? openSeconds)
    {
        var waits = new HelloWaits();
        await using var master = await OpenAsync(waits,
            slowPeerTimeout: slowPeerSeconds is { } slowPeer ? TimeSpan.FromSeconds(slowPeer) : null,
            openTimeout: openSeconds is { } open ? TimeSpan.FromSeconds(open) : null);
        using var silent = await waits.ConnectAsync(master);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });

        waits.Time.Advance(TimeSpan.FromSeconds(deadlineSeconds) - Tick);
        Assert.Equal(0, waits.Time.DeliverDueTimers());

        waits.Time.Advance(Tick);
        Assert.Equal(1, waits.Time.DeliverDueTimers());
        Assert.Empty(await waits.EndAsync(silent));
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);

        await using var later = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        Assert.Equal(master.Position, later.Position);
    }

    // The baseline is taken after a first child has done what the child beside the storm does, so that whatever the
    // master keeps for a child's writes it holds before the storm as well.
    [Fact]
    public async Task Five_hundred_silent_connections_stop_no_child_and_leave_the_master_holding_exactly_what_it_held_before()
    {
        var allocator = new CountingNativeAllocator();
        var waits = new HelloWaits();
        await using var master = await OpenAsync(waits, allocator);
        await using (var first = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() }))
        {
            await WriteAndDeleteAsync(first, master);
        }

        await ConnectionProbe.NoneAsync(master);
        var before = HeldInventory.ExpectAtRest(master, allocator);
        var timers = waits.Time.LiveTimers;
        var peers = new Peer[Storm];

        try
        {
            await waits.ConnectAsync(master, peers);
            await using (var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() }))
            {
                await WriteAndDeleteAsync(child, master);

                waits.Time.Advance(DefaultDeadline);
                Assert.Equal(Storm, waits.Time.DeliverDueTimers());
                foreach (var peer in peers)
                {
                    Assert.Empty(await peer.ReceiveUntilTheEndAsync());
                }

                Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
                await WriteAndDeleteAsync(child, master);
            }

            await ConnectionProbe.NoneAsync(master);
            await using (var later = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() }))
            {
                Assert.Equal(master.Position, later.Position);
            }

            await ConnectionProbe.NoneAsync(master);
            ExpectSameHeld(before, HeldInventory.ExpectAtRest(master, allocator));
            Assert.Equal(timers, waits.Time.LiveTimers);
        }
        finally
        {
            foreach (var peer in peers)
            {
                peer?.Dispose();
            }
        }
    }

    [Fact]
    public async Task A_close_ends_the_connections_that_have_not_introduced_themselves_at_once_while_the_clock_stands_still()
    {
        var allocator = new CountingNativeAllocator();
        var waits = new HelloWaits();
        await using var master = await OpenAsync(waits, allocator);
        var handshake = await Handshake.RecordSettledAsync(master);
        using var silent = await waits.ConnectAsync(master);
        using var partial = await waits.ConnectAsync(master);
        await partial.SendBytesAsync(handshake.Hello.Bytes.AsMemory(..^1), completedFrames: 0);

        await master.CloseAsync().AsTask().WaitAsync(Bound);

        Assert.Empty(await silent.ReceiveUntilTheEndAsync());
        Assert.Empty(await partial.ReceiveUntilTheEndAsync());
        Assert.Equal(0, waits.Time.LiveTimers);
        allocator.ExpectEverythingReturned();
    }

    // A write through the child and one on the master that the child applies, which leave the rows as they were.
    private static async Task WriteAndDeleteAsync(EngineDatabase child, EngineDatabase master)
    {
        await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask().WaitAsync(Bound);
        var deleted = await master.Set<PieceSchema.Piece>().DeleteAsync(1L).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(deleted.Position).AsTask().WaitAsync(Bound);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
    }

    private static void ExpectSameHeld(HeldMemory before, HeldMemory after)
    {
        Assert.Empty(HeldInventory.Added(after.Arrays, before.Arrays));
        Assert.Empty(HeldInventory.Added(before.Arrays, after.Arrays));
        Assert.Equal(before.Charged, after.Charged);
        Assert.Equal(before.GrantedSegments, after.GrantedSegments);
        Assert.Equal(before.DeliveryCapacityBytes, after.DeliveryCapacityBytes);
    }

    // A master with the SlowPeerTimeout given or the default, whose OpenTimeout lies far beyond the bound unless one is given.
    // It has no limit of descriptors, so that no silent connection holds another up (DescriptorReserveTests).
    private static Task<EngineDatabase> OpenAsync(HelloWaits waits, CountingNativeAllocator? allocator = null, TimeSpan? slowPeerTimeout = null,
        TimeSpan? openTimeout = null) =>
        ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            OpenTimeout = openTimeout ?? ReplicationNodes.BeyondTheBound,
            SlowPeerTimeout = slowPeerTimeout ?? new LatticeDatabaseOptions().SlowPeerTimeout,
        }, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            DeliveryTime = waits.Time,
            BeforeHelloRead = waits.ObserveRead,
            DescriptorLimit = () => null,
        });
}
