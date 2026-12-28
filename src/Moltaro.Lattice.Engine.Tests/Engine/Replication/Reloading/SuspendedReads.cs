using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// Reads of the kinds given, each on a thread of its own and suspended where it has taken the table of its set and has not
// entered the protection of reads (EngineDatabase.ArmSlotSwitch). The slots of the protection are held only while the reads
// are brought there.
internal sealed class SuspendedReads : IDisposable
{
    private readonly List<HeldEngineCallback> _holds = [];

    private readonly Dictionary<string, Task<long[]>> _reads = [];

    private SuspendedReads()
    {
    }

    public IReadOnlyDictionary<string, Task<long[]>> Reads => _reads;

    public static async Task<SuspendedReads> StartAsync(EngineDatabase child, EntryReads reads, IEnumerable<string> kinds)
    {
        var suspended = new SuspendedReads();
        using var full = new HeldSlots(child);
        foreach (var kind in kinds)
        {
            var held = new HeldEngineCallback();
            suspended._holds.Add(held);
            child.ArmSlotSwitch(held.Hold);
            var read = reads.Begin(kind);
            suspended._reads.Add(kind, read);
            await held.ReachedAsync(read);
        }

        return suspended;
    }

    public void Release()
    {
        foreach (var held in _holds)
        {
            Assert.False(held.HasContinued, "A suspended read went on by itself.");
            held.Release();
        }
    }

    // Each read found the new load, whole. One of many steps may have been refused instead: its first step had begun before
    // the reload.
    public async Task ExpectTheNewLoadOrNoneAsync(long round)
    {
        foreach (var (kind, read) in _reads)
        {
            try
            {
                EntryReads.ExpectRound(kind, round, await read.WaitAsync(Bound));
            }
            catch (LatticeException failure) when (failure.Error == LatticeErrorEnum.Unavailable && !EntryReads.SingleKinds.Contains(kind))
            {
            }
        }
    }

    public void Dispose()
    {
        foreach (var held in _holds)
        {
            held.Dispose();
        }
    }
}
