using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A read that may wait, on a thread the test can look at. A wait blocks the thread of the caller, and that is all the
// caller sees of it: however the engine waits, a read that has not returned and whose thread is blocked is waiting.
internal static class ReadingThread
{
    // On a thread of its own, unless the options say otherwise.
    public static Task<T> Run<T>(Func<T> read, TaskCreationOptions options = TaskCreationOptions.LongRunning)
    {
        var call = new Call();

        return Task.Factory.StartNew(started =>
        {
            ((Call)started!).Thread = Thread.CurrentThread;
            return read();
        }, call, CancellationToken.None, options, TaskScheduler.Default);
    }

    // Of a read begun here.
    public static bool IsBlocked(Task read) =>
        !read.IsCompleted && ((Call)read.AsyncState!).Thread is { } thread && thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin);

    // None of the reads has ended, and each has been seen blocked since the call, not all of them at one look: a read whose
    // time is nearly up wakes every millisecond to look at its clock. The wait ends before a hold of the reload does, whose
    // failure would hide this one.
    public static Task WaitingAsync(IReadOnlyCollection<Task> reads, Action? beforeEachLook = null)
    {
        var unseen = reads.ToList();

        return Eventually.HoldsAsync(() =>
        {
            beforeEachLook?.Invoke();
            ExpectWaiting(reads);
            unseen.RemoveAll(IsBlocked);
            return unseen.Count == 0;
        }, () => $"{unseen.Count} of {reads.Count} reads were not seen blocked in a wait for the reload.", Bound / 2);
    }

    public static void ExpectWaiting(IEnumerable<Task> reads) => Assert.All(reads, read =>
        Assert.False(read.IsCompleted, $"A read did not wait for the reload: it ended {read.Status}, {read.Exception?.InnerException?.Message}"));

    private sealed class Call
    {
        private volatile Thread? _thread;

        public Thread? Thread
        {
            get => _thread;
            set => _thread = value;
        }
    }
}
