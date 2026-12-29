using System.Diagnostics;
using System.Globalization;

namespace Moltaro.Lattice.TestSupport.Diagnostics;

// How long work waited for a thread of the pool of this process, on which the timers, the sockets and the continuations of
// the engine run: a thread of its own puts one item into the pool a few times a second and keeps the longest wait. For
// diagnosis only: it fails nothing, and it allocates nothing, because tests beside it count what the process allocates.
internal sealed class PoolWatch : IThreadPoolWorkItem
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(250);

    // Static because the process has one pool; null in a process that no test project started.
    private static PoolWatch? _ofThisProcess;

    private readonly AutoResetEvent _taken = new(false);

    // When the item now in the pool was put in, 0 while none is.
    private long _putIn;

    // The end of the longest wait is written before the wait itself.
    private long _longestTicks;
    private long _longestUntil;

    // xUnit makes one before the first test of an assembly (Directory.Build.targets).
    public PoolWatch()
    {
        _ofThisProcess = this;
        new Thread(Watch) { IsBackground = true, Name = nameof(PoolWatch) }.Start();
    }

    // How the pool stands now, and the longest wait since the start, one that has not ended included.
    public static string Describe()
    {
        var now = $"the pool has {ThreadPool.ThreadCount} threads and {ThreadPool.PendingWorkItemCount} items waiting for one";

        if (_ofThisProcess is not { } watch)
        {
            return now;
        }

        // First: a wait that ends after it is among the longest by the time they are read.
        var putIn = Volatile.Read(ref watch._putIn);
        var longest = new TimeSpan(Volatile.Read(ref watch._longestTicks));
        var until = new DateTime(Volatile.Read(ref watch._longestUntil), DateTimeKind.Utc);

        if (putIn != 0 && Stopwatch.GetElapsedTime(putIn) is var waiting && waiting > longest)
        {
            longest = waiting;
            until = DateTime.UtcNow;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{now}, and one waited at most {longest.TotalSeconds:0.0} s, until {until:HH:mm:ss} UTC");
    }

    void IThreadPoolWorkItem.Execute()
    {
        var waited = Stopwatch.GetElapsedTime(_putIn).Ticks;

        if (waited > _longestTicks)
        {
            Volatile.Write(ref _longestUntil, DateTime.UtcNow.Ticks);
            Volatile.Write(ref _longestTicks, waited);
        }

        Volatile.Write(ref _putIn, 0);
        _taken.Set();
    }

    private void Watch()
    {
        while (true)
        {
            Volatile.Write(ref _putIn, Stopwatch.GetTimestamp());
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            _taken.WaitOne();
            Thread.Sleep(Pause);
        }
    }
}
