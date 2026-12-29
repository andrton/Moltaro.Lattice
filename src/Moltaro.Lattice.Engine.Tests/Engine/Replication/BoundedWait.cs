using Moltaro.Lattice.TestSupport.Diagnostics;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// A wait of the test support of replication within the bound of the tests (TestWait.Bound), or within a bound of its own
// that a test sizes for a larger work. At the bound it fails with a TimeoutException that says what did not end and how the
// pool of threads stood, so that the output kept of a failed run says which wait it was; the timeout of the bound is its
// inner exception. What the awaited task itself ends with passes unchanged.
internal static class BoundedWait
{
    public static Task ForAsync(Task task, string awaited) => ForAsync(task, awaited, Bound);

    public static Task ForAsync(Task task, string awaited, TimeSpan bound) => ForAsync(task, awaited, bound, state: null);

    // The state, when given, is read once the bound is reached and joins the message: how far the work had come.
    public static async Task ForAsync(Task task, string awaited, TimeSpan bound, Func<string>? state)
    {
        try
        {
            await task.WaitAsync(bound);
        }
        catch (TimeoutException exception) when (!task.IsCompleted)
        {
            var reached = state is null ? "" : $"{state()}; ";

            throw new TimeoutException($"{awaited} did not end within the bound of {bound}. At the bound: {reached}{PoolWatch.Describe()}.", exception);
        }
    }
}
