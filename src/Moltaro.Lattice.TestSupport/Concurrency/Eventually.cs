using System.Diagnostics;
using Xunit;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.TestSupport.Concurrency;

// Waits for what a node does at its own pace: a child may lag behind its master, and a master learns that a
// child has gone only when its connection ends. Where no wait of the engine covers the condition, a test
// waits here, for instance for a child to be at a position without a wait for a position of the engine: the
// condition is read about once a millisecond, outside every lock of the engine, and the test fails with the
// message given when it does not hold within the bound of these tests.
internal static class Eventually
{
    public static async Task HoldsAsync(Func<bool> condition, string failure)
    {
        var waited = Stopwatch.StartNew();

        while (!condition())
        {
            if (waited.Elapsed > Bound)
            {
                Assert.Fail(failure);
            }

            await Task.Delay(1);
        }
    }

    // The child has applied the position: its own position is that one.
    public static Task AtAsync(ILatticeDatabase child, LatticePosition position) =>
        HoldsAsync(() => child.Position.Equals(position), $"The child did not reach the position {position} within the bound.");
}
