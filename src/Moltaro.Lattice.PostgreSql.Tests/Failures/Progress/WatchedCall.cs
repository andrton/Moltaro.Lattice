using System.Diagnostics;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// One commit or save of the base that a WatchedProvider watches: when it began, how often and when last its session
// reported progress, and when it ended. Times are timestamps of Stopwatch.
internal sealed class WatchedCall
{
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastProgress;
    private int _reports;
    private long _endedAt;

    public long Began { get; } = Stopwatch.GetTimestamp();

    public int Reports => Volatile.Read(ref _reports);

    // 0 before the first report.
    public long LastProgress => Volatile.Read(ref _lastProgress);

    public long EndedAt => Volatile.Read(ref _endedAt);

    public Task Ended => _ended.Task;

    // What the call reported; null while it runs and when it succeeded.
    public Exception? Failure { get; private set; }

    public void Report()
    {
        Volatile.Write(ref _lastProgress, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _reports);
    }

    public void End(Exception? failure)
    {
        Failure = failure;
        Volatile.Write(ref _endedAt, Stopwatch.GetTimestamp());
        _ended.TrySetResult();
    }
}
