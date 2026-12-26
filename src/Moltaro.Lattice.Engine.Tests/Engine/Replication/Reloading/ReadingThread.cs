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
