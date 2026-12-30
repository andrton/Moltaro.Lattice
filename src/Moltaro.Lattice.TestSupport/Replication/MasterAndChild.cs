using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.TestSupport.Replication;

// For tests in which a master and its children run in one process.
internal static class MasterAndChild
{
    // A child may lag behind its master, so tests wait for a change to arrive, within the bound of a test.
    public static async Task EventuallyAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TestWait.Bound);
        while (!condition())
        {
            await Task.Delay(5, timeout.Token);
        }
    }
}
