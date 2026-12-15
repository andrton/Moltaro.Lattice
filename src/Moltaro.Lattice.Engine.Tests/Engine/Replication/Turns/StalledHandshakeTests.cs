using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// Connections that stall in their handshake, one that sends no byte and one that sends all of a Hello but
// its last byte, hold only buffers the size of a handshake, not charged, until the master ends them at its
// OpenTimeout, after which the master holds nothing for them; a healthy child loads and writes beside them
// meanwhile (the remarks of LatticeDatabaseOptions.ConcurrentChildLoadLimit). The master gives a
// connection the short OpenTimeout of the tests (ReplicationNodes.ShortOpenTimeout); the stalled
// connections connect before the healthy child, so the master has accepted them when the child is Ready.
// Once they have ended, a test waits until the master reports no array it does not charge.
public sealed class StalledHandshakeTests
{
    [Fact(Skip = TurnsAndSendDeadlines.NotImplemented)]
    public async Task Stalled_handshakes_add_nothing_to_the_charge_while_a_healthy_child_loads_and_writes_beside_them()
    {
        var allocator = new CountingNativeAllocator();
        await using var master = await OpenAsync(allocator);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        var handshake = await TurnMaster.RecordHandshakeAsync(master);

        using var silent = await Peer.ConnectAsync(master.ListenUri!);
        using var partial = await Peer.ConnectAsync(master.ListenUri!);
        await partial.SendAsync(new WireFrame(handshake.Hello.Bytes[..^1]));
        await using var healthy = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        await healthy.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, name: 8)).AsTask().WaitAsync(Bound);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        var beside = master.InspectHeld();

        Assert.Empty(await silent.ReceiveUntilTheEndAsync());
        Assert.Empty(await partial.ReceiveUntilTheEndAsync());
        var after = await SettledAsync(master, allocator);

        Assert.Equal(after.Charged, beside.Charged);
        Assert.All(HeldInventory.Added(beside.Arrays, after.Arrays), array => Assert.InRange(array.Length, 0, TurnMaster.HandshakeFrame));
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(3L));
        Assert.Equal(LatticeConnectionStateEnum.Connected, healthy.GetLocalStatus().Connection);
    }

    [Fact]
    public async Task Stalled_handshakes_are_ended_at_the_masters_OpenTimeout_and_leave_nothing_held()
    {
        var allocator = new CountingNativeAllocator();
        await using var master = await OpenAsync(allocator);
        var handshake = await TurnMaster.RecordHandshakeAsync(master);
        var rest = HeldInventory.ExpectAtRest(master, allocator);

        using var silent = await Peer.ConnectAsync(master.ListenUri!);
        using var partial = await Peer.ConnectAsync(master.ListenUri!);
        await partial.SendAsync(new WireFrame(handshake.Hello.Bytes[..^1]));

        Assert.Empty(await silent.ReceiveUntilTheEndAsync());
        Assert.Empty(await partial.ReceiveUntilTheEndAsync());

        await Eventually.HoldsAsync(() => master.Budget.Charged == rest.Charged, "The master still charges memory for the stalled connections.");
        var after = await SettledAsync(master, allocator);
        Assert.Empty(HeldInventory.Added(after.Arrays, rest.Arrays));
    }

    private static Task<EngineDatabase> OpenAsync(CountingNativeAllocator allocator) =>
        TurnMaster.OpenAsync(limit: 1, new EngineTestInputs { Allocator = allocator, DisableBackgroundMaintenance = true }, ReplicationNodes.ShortOpenTimeout);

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
