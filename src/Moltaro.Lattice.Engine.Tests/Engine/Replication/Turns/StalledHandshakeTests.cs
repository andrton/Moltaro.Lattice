using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// Connections that stall in their handshake, one silent and one that sends all of a Hello but its last
// byte, hold only buffers the size of a handshake, not charged, until the master ends them at the deadline of
// their Hello, on the clock of delivery that the test moves (HelloWaits); then it holds nothing for them (the
// remarks of LatticeDatabaseOptions.ConcurrentChildLoadLimit). Once they have ended, a test waits until the
// master reports no array it does not charge.
public sealed class StalledHandshakeTests
{
    // A third of the SlowPeerTimeout of TurnMaster.
    private static readonly TimeSpan Deadline = ReplicationNodes.BeyondTheBound / 3;

    // The stalled connections connect before the healthy child, so the master has accepted them when the
    // child is Ready.
    [Fact]
    public async Task Stalled_handshakes_add_nothing_to_the_charge_while_a_healthy_child_loads_and_writes_beside_them()
    {
        var allocator = new CountingNativeAllocator();
        var waits = new HelloWaits();
        await using var master = await OpenAsync(allocator, waits);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await Handshake.RecordSettledAsync(master);

        using var silent = await waits.ConnectAsync(master);
        using var partial = await waits.ConnectAsync(master);
        await waits.SendPartAsync(partial, handshake.Hello.Bytes.AsMemory(..^1));
        await using var healthy = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        await healthy.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, name: 8)).AsTask().WaitAsync(Bound);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        var beside = master.InspectHeld();

        waits.Time.Advance(Deadline);
        Assert.Equal(2, waits.Time.DeliverDueTimers());
        Assert.Empty(await waits.EndAsync(silent));
        Assert.Empty(await waits.EndAsync(partial));
        var after = await SettledAsync(master, allocator);

        var stalled = HeldInventory.Added(beside.Arrays, after.Arrays);
        Assert.Equal(after.Charged, beside.Charged);
        Assert.NotEmpty(stalled);
        Assert.All(stalled, array => Assert.InRange(array.Length, 0, TurnMaster.HandshakeFrame));
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(3L));
        Assert.Equal(LatticeConnectionStateEnum.Connected, healthy.GetLocalStatus().Connection);
    }

    [Fact]
    public async Task Stalled_handshakes_are_ended_at_the_deadline_of_their_Hello_and_leave_nothing_held()
    {
        var allocator = new CountingNativeAllocator();
        var waits = new HelloWaits();
        await using var master = await OpenAsync(allocator, waits);
        var handshake = await Handshake.RecordSettledAsync(master);
        var rest = HeldInventory.ExpectAtRest(master, allocator);

        using var silent = await waits.ConnectAsync(master);
        using var partial = await waits.ConnectAsync(master);
        await waits.SendPartAsync(partial, handshake.Hello.Bytes.AsMemory(..^1));

        waits.Time.Advance(Deadline);
        Assert.Equal(2, waits.Time.DeliverDueTimers());
        Assert.Empty(await waits.EndAsync(silent));
        Assert.Empty(await waits.EndAsync(partial));

        await Eventually.HoldsAsync(() => master.Budget.Charged == rest.Charged, "The master still charges memory for the stalled connections.");
        var after = await SettledAsync(master, allocator);
        Assert.Empty(HeldInventory.Added(after.Arrays, rest.Arrays));
    }

    private static Task<EngineDatabase> OpenAsync(CountingNativeAllocator allocator, HelloWaits waits) =>
        TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            DeliveryTime = waits.Time,
            BeforeHelloRead = waits.ObserveRead,
        });

    // Once the arrays the master reports are what it charges (HeldInventory.ExpectAtRest).
    private static async Task<HeldMemory> SettledAsync(EngineDatabase master, CountingNativeAllocator allocator)
    {
        await Eventually.HoldsAsync(() =>
        {
            var held = master.InspectHeld();
            return HeldInventory.Inventory(held) + held.Headroom == held.Charged;
        }, "The master reports arrays it does not charge after the stalled connections have ended.");

        return HeldInventory.ExpectAtRest(master, allocator);
    }
}
