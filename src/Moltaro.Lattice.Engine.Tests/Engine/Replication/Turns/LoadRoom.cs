using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// Leaves exactly the bytes given free under the memory limit of a master: an array held through the
// budget (HeldInventory.LeaveAbout) leaves 8 to 15 bytes more, and a reservation of no array takes them,
// so that a test can give back a few bytes (Give). Dispose releases the array first, so that a load that
// waits for memory is woken once with room for it.
internal sealed class LoadRoom : IDisposable
{
    private readonly EngineDatabase _master;

    private readonly IDisposable _backing;

    private long _extra;

    private LoadRoom(EngineDatabase master, IDisposable backing, long extra)
    {
        _master = master;
        _backing = backing;
        _extra = extra;
    }

    public static LoadRoom Leave(EngineDatabase master, long room)
    {
        var backing = HeldInventory.LeaveAbout(master, room + 8, out var left);
        var extra = left - room;

        Assert.True(master.Budget.TryReserveWithinLimit(extra), "The budget refused the bytes beside the held array.");
        Assert.Equal(room, master.Counters.MemoryLimit - master.Budget.Charged);
        return new LoadRoom(master, backing, extra);
    }

    public void Give(long bytes)
    {
        Assert.InRange(bytes, 1, _extra);
        _extra -= bytes;
        _master.Budget.Release(bytes);
    }

    public void Dispose()
    {
        _backing.Dispose();

        if (_extra > 0)
        {
            _master.Budget.Release(_extra);
            _extra = 0;
        }
    }
}
