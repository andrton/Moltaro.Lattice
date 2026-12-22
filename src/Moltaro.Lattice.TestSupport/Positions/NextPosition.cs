using Moltaro.Lattice.TestSupport.Concurrency;
using Xunit;

namespace Moltaro.Lattice.TestSupport.Positions;

// Waits for a database to move past the position it holds now, by a write it publishes or applies, for a test that
// reads between writes that never pause; it stops waiting once those writers have stopped.
internal static class NextPosition
{
    public static void OrEnd(ILatticeDatabase database, Task writers)
    {
        var seen = database.Position;

        Assert.True(SpinWait.SpinUntil(() => !database.Position.Equals(seen) || writers.IsCompleted, TestWait.Bound),
            "The position did not move while the writers ran.");
    }
}
