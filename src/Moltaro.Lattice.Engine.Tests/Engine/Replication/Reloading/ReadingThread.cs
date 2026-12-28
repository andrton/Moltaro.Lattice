using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A read that may wait, on a thread the test can look at. A wait blocks the thread of the caller, and that is all the
// caller sees of it: however the engine waits, a read that has not returned and whose thread is blocked is waiting.
internal static class ReadingThread
{
    // The read on this thread, for the clock it looks at.
    [ThreadStatic]
    private static Call? _current;

    // On a thread of its own, unless the options say otherwise.
    public static Task<T> Run<T>(Func<T> read, TaskCreationOptions options = TaskCreationOptions.LongRunning)
    {
        var call = new Call();

        return Task.Factory.StartNew(started =>
        {
            _current = (Call)started!;
            _current.Thread = Thread.CurrentThread;
            return read();
        }, call, CancellationToken.None, options, TaskScheduler.Default);
    }

    // For the clock of the reads: the read on this thread looks at it.
    public static void CountLook() => _current?.CountLook();

    // Of a read begun here.
    public static bool IsBlocked(Task read) =>
        !read.IsCompleted && CallOf(read).Thread is { } thread && thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin);

    // None of the reads has ended, and each has been seen to wait since the call: its thread was blocked, or it looked twice
    // at its clock. The looks count because a read whose time is nearly up waits a millisecond between two of them, and on one
    // busy processor such a wait can pass without the thread ever blocking. That it waits there and does not spin has a test
    // of its own (ReloadReadTimeoutTests). The wait ends before a hold of the reload does, whose failure would hide this one.
    public static Task WaitingAsync(IReadOnlyCollection<Task> reads, Action? beforeEachLook = null)
    {
        var unseen = reads.Select(read => (Read: read, Looks: CallOf(read).Looks)).ToList();

        return Eventually.HoldsAsync(() =>
        {
            beforeEachLook?.Invoke();
            ExpectWaiting(reads);
            unseen.RemoveAll(waiting => IsBlocked(waiting.Read) || CallOf(waiting.Read).Looks >= waiting.Looks + 2);
            return unseen.Count == 0;
        }, () => $"{unseen.Count} of {reads.Count} reads were not seen to wait for the reload.", Bound / 2);
    }

    public static void ExpectWaiting(IEnumerable<Task> reads) => Assert.All(reads, read =>
        Assert.False(read.IsCompleted, $"A read did not wait for the reload: it ended {read.Status}, {read.Exception?.InnerException?.Message}"));

    private static Call CallOf(Task read) => (Call)read.AsyncState!;

    private sealed class Call
    {
        private volatile Thread? _thread;

        private int _looks;

        public int Looks => Volatile.Read(ref _looks);

        public Thread? Thread
        {
            get => _thread;
            set => _thread = value;
        }

        public void CountLook() => Interlocked.Increment(ref _looks);
    }
}
