using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// A load that waits for memory records the bytes it needs, and a release wakes it only when they then fit
// (Storage.Budgeting.MemoryBudget.BeginRetry): a release that leaves it short counts no free for it, and it does
// not try again. A test counts the attempts (EngineTestInputs.BeforeChildLoadReservation), leaves the room it
// needs (LoadRoom), and learns the bytes of a load from a child that loads first.
public sealed class LoadWakeTests
{
    private const long Limit = 8L * InstanceBudget.Segment;

    [Fact]
    public async Task A_waiting_load_is_not_woken_by_a_free_after_which_its_bytes_do_not_fit()
    {
        var reservations = new ConcurrentQueue<long>();
        await using var master = await TurnMaster.OpenAsync(limit: 1, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeChildLoadReservation = reservations.Enqueue,
        }, memoryLimit: Limit);
        await using var measured = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var loadBytes = Assert.Single(reservations);
        using var room = LoadRoom.Leave(master, loadBytes - 2);

        await using var waiting = TurnChild.Start(master);
        await Eventually.HoldsAsync(() => reservations.Count == 2 && master.LoadTurns!.Held == 1 && master.Budget.HasWaiter,
            "The child whose turn came did not try to reserve its load and wait for memory.");
        var frees = master.Budget.Frees;

        room.Give(1);

        Assert.Equal(frees, master.Budget.Frees);
        Assert.Equal(2, reservations.Count);
        Assert.False(waiting.Replied);

        room.Give(1);
        await waiting.ReleaseAsync();

        Assert.Equal(3, reservations.Count);
        Pieces.ExpectSameAt(master, waiting.Child);
    }
}
