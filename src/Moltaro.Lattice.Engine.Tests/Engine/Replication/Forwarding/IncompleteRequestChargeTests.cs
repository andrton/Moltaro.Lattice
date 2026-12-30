using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A connection that holds an incomplete forwarded request returns all it holds when it ends: by the reset of
// its child, by the expiry of its claim on delivery, or by the close of the master. A child made by hand
// (LoadedPeer) sends all frames of an Upsert of "code" but its last. Afterwards the master is at rest
// (HeldInventory.ExpectAtRest) and holds the arrays of the healthy child's connection and no others.
public sealed class IncompleteRequestChargeTests
{
    private static readonly TimeSpan SlowPeerTimeout = TimeSpan.FromSeconds(10);

    // The structures of a connection on a master that report arrays (HeldInventory.Structures).
    private static readonly string[] ConnectionStructures = ["FrameConnection", "MessageAssembler", "BlockImport", "RootFramer", "TransferBuffer"];

    // The claim expires on the master's clock of delivery: a write the hand-made child, which has confirmed its
    // load, never acknowledges, made before the healthy child connects, so that only the hand-made child has a
    // claim when the clock moves. The healthy child goes on writing.
    [Theory]
    [InlineData("reset")]
    [InlineData("claim expiry")]
    [InlineData("close")]
    public async Task A_connection_holding_an_incomplete_forwarded_request_returns_all_it_holds_when_it_ends_and_a_healthy_child_goes_on(string end)
    {
        var time = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        var requestFrames = 0;
        var master = await LoadedPeer.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = MarkedRoot.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            SlowPeerTimeout = SlowPeerTimeout,
        }, new EngineTestInputs
        {
            // Nothing else has a time that passes, so that no silence ends the hand-made child in place of what the case names.
            DeliveryTime = time,
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            ObserveMasterRequestFrame = _ => Interlocked.Increment(ref requestFrames),
        });
        EngineDatabase? healthy = null;

        try
        {
            var handshake = await Handshake.RecordSettledAsync(master);
            List<HeldArray> healthyArrays;

            if (end == "claim expiry")
            {
                using var loaded = await LoadedPeer.ConnectAsync(master, handshake);
                await loaded.ConfirmLoadAsync(master);
                await master.Set("Marked").InsertAsync(MarkedRoot.RecordOf(master.Set("Marked").EntityType, "claimed"));
                var alone = ConnectionArrays(master);
                healthy = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
                healthyArrays = HeldInventory.Added(ConnectionArrays(master), alone);

                await HoldIncompleteRequestAsync(loaded, () => Volatile.Read(ref requestFrames));

                // The claim is the one deadline left once the last send to the healthy child has ended.
                await time.AdvanceOnceArmedAsync(SlowPeerTimeout, SlowPeerTimeout);
                await Eventually.HoldsAsync(() =>
                {
                    time.DeliverDueTimers();
                    return HoldsOnly(master, healthyArrays);
                }, "The master still holds the connection whose claim expired.");
            }
            else
            {
                healthy = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
                healthyArrays = ConnectionArrays(master);
                using var loaded = await LoadedPeer.ConnectAsync(master, handshake);
                await HoldIncompleteRequestAsync(loaded, () => Volatile.Read(ref requestFrames));

                if (end == "close")
                {
                    // The hand-made child never ends its side of the connection: the close ends it once the
                    // grace of SlowPeerTimeout has passed on the clock of delivery.
                    var closing = master.CloseAsync().AsTask();
                    await Eventually.HoldsAsync(() =>
                    {
                        time.Advance(SlowPeerTimeout);
                        time.DeliverDueTimers();
                        return closing.IsCompleted;
                    }, "The close of the master did not complete once its grace had passed.");
                    await closing;

                    allocator.ExpectEverythingReturned();
                    Assert.Equal(0, master.Budget.Charged);
                    return;
                }

                loaded.Peer.Reset();
                await Eventually.HoldsAsync(() => HoldsOnly(master, healthyArrays),
                    "The master still holds the connection that was reset.");
            }

            HeldInventory.ExpectAtRest(master, allocator);
            Assert.Equal(LatticeConnectionStateEnum.Connected, healthy.GetLocalStatus().Connection);

            var marked = healthy.Set("Marked");
            await marked.InsertAsync(MarkedRoot.RecordOf(marked.EntityType, "healthy")).AsTask().WaitAsync(Bound);
            Assert.True(master.Set("Marked").TryGet("healthy", out _, out _));
        }
        finally
        {
            if (healthy is not null)
            {
                await healthy.DisposeAsync().AsTask().WaitAsync(Bound);
            }

            await master.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    // Sends every frame of the request but its last, and returns once the master has received them.
    private static async Task HoldIncompleteRequestAsync(LoadedPeer loaded, Func<int> received)
    {
        var before = received();
        var frames = loaded.RequestFrames(1, loaded.UpsertOfCode(), framePayload: 8, firstPayload: ForwardPayload.FirstRequestPayload);
        Assert.True(frames.Count > 2, "The request does not have several frames.");

        foreach (var frame in frames.SkipLast(1))
        {
            await loaded.Peer.SendAsync(frame);
        }

        await Eventually.HoldsAsync(() => received() == before + frames.Count - 1, "The master did not receive the frames of the request.");
    }

    private static List<HeldArray> ConnectionArrays(EngineDatabase master) => ConnectionArrays(master.InspectHeld());

    private static List<HeldArray> ConnectionArrays(HeldMemory held) => [.. held.Arrays.Where(array => ConnectionStructures.Contains(array.Owner))];

    // The master holds the arrays of the healthy child's connection and no others, and the charge of those that ended
    // went with them: a connection's buffers leave the inventory a step before their charge (FrameConnection.ReleaseBacking).
    private static bool HoldsOnly(EngineDatabase master, List<HeldArray> healthyArrays)
    {
        var held = master.InspectHeld();

        return SameArrays(ConnectionArrays(held), healthyArrays) && held.Charged == HeldInventory.Inventory(held) + held.Headroom;
    }

    private static bool SameArrays(List<HeldArray> arrays, List<HeldArray> expected) =>
        arrays.Count == expected.Count && HeldInventory.Added(arrays, expected).Count == 0;
}
