using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Reads that go on long after they began. What they find has to be one load, whole, and none that had ended when they went on.
internal sealed class LateReads : IDisposable
{
    private readonly SuspendedReads? _suspended;

    private readonly IReadOnlyDictionary<string, Task<long[]>> _reads;

    private long _earliest;

    // Suspended before the protection of the reads.
    public LateReads(SuspendedReads suspended)
    {
        _suspended = suspended;
        _reads = suspended.Reads;
    }

    // Begun during a reload to the round, so it waits.
    public LateReads(string kind, Task<long[]> waiting, long round)
    {
        _reads = new Dictionary<string, Task<long[]>> { [kind] = waiting };
        _earliest = round;
        IsReleased = true;
    }

    public int Count => _reads.Count;

    public bool IsReleased { get; private set; }

    // They go on, and no load before that of the round can be read any more.
    public void Release(long earliest)
    {
        if (IsReleased)
        {
            return;
        }

        IsReleased = true;
        _earliest = earliest;
        _suspended!.Release();
    }

    // During a reload to the round: none of them has found an earlier one.
    public void ExpectNoneOfBefore(long round)
    {
        foreach (var (kind, read) in _reads.Where(read => read.Value.IsCompletedSuccessfully))
        {
            Assert.Fail($"The read '{kind}' found the round {read.Result[0]} during the reload to the round {round}.");
        }
    }

    // One of many steps may have been refused instead, when its first step had begun before a reload.
    public async Task ExpectAsync(long latest)
    {
        foreach (var (kind, read) in _reads)
        {
            try
            {
                Assert.InRange(EntryReads.OneRound(kind, await read.WaitAsync(Bound)), _earliest, latest);
            }
            catch (LatticeException failure) when (failure.Error == LatticeErrorEnum.Unavailable && !EntryReads.SingleKinds.Contains(kind))
            {
            }
        }
    }

    public void Dispose() => _suspended?.Dispose();
}
