using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// A wait of the test support of replication within the bound of the tests (TestWait.Bound), or within a
// bound of its own that a test sizes for a larger work, that says what it waited for: a wait that reaches
// the bound fails with a TimeoutException whose message names what did not end, the timeout of the bound as
// its inner exception, so that the output kept of a failed run says which wait it was. What the awaited
// task itself ends with passes unchanged.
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
            var reached = state is null ? "" : $" At the bound: {state()}.";

            throw new TimeoutException($"{awaited} did not end within the bound of {bound}.{reached}", exception);
        }
    }
}
