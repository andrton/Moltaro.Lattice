using System.Collections.Concurrent;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// Whether a task that failed was left with nobody to observe it: an application may stop on
// TaskScheduler.UnobservedTaskException. A test that uses it forces collections, so it belongs to
// ForcedGarbageCollectionCollection.
internal static class UnobservedFailures
{
    // Runs the work, which must let go of every task it leaves, and looks for a failure with the message given.
    public static async Task ExpectNoneAsync(string message, Func<Task> work)
    {
        var unobserved = new ConcurrentQueue<Exception>();
        void Note(object? sender, UnobservedTaskExceptionEventArgs args) => unobserved.Enqueue(args.Exception);

        TaskScheduler.UnobservedTaskException += Note;
        try
        {
            await work();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Note;
        }

        Assert.DoesNotContain(unobserved, error => error.ToString().Contains(message, StringComparison.Ordinal));
    }
}
