using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Constants;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;

namespace Moltaro.Lattice.Engine.Tests.Engine.Positions;

// What a wait for a position takes that is not published yet: a forwarded write waits for its own on the child
// (docs/design/write-path.md, "Waiting for a published position").
[Collection<ManagedAllocationCollection>]
public sealed class PositionWaitAllocationTests
{
    // 584 bytes on .NET 10. A second asynchronous method around the wait takes 160 more.
    private const long MostBytes = 650;

    private const int Waits = 1_000;

    [Fact(Skip = "The figures belong to the optimized build that ships; a Debug build allocates more on its asynchronous paths.",
        SkipType = typeof(WriteUnitBaseTests), SkipUnless = nameof(WriteUnitBaseTests.Optimized))]
    public async Task A_wait_for_a_later_position_allocates_at_most_650_bytes()
    {
        var clock = new PositionClock(history: 1, ReadyLifecycle.Of(this));

        await WaitAsync(clock);
        var allocated = await WaitAsync(clock);

        Assert.True(allocated <= Waits * MostBytes, $"A wait allocated {allocated / Waits} bytes.");
    }

    // The bytes this thread allocates for the waits, each for the next position, which is published before the next wait.
    private static async Task<long> WaitAsync(PositionClock clock)
    {
        var waits = new Task[Waits];
        var allocated = 0L;

        for (var index = 0; index < Waits; index++)
        {
            var next = clock.At(clock.Sequence + 1);
            var before = GC.GetAllocatedBytesForCurrentThread();
            waits[index] = clock.WaitAsync(next, TimeSpan.FromMinutes(1), CancellationToken.None).AsTask();
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;

            clock.Publish(next.Sequence);
            clock.Wake();
        }

        await Task.WhenAll(waits);

        return allocated;
    }
}
