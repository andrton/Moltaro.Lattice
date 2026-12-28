using System.Diagnostics;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// One commit, or save or move of the base, that a WatchedProvider watches: when it began, how often and when last its
// session reported progress, for how long it reported none, and when it ended. Times are timestamps of Stopwatch. The gate
// protects the longest silence, since a report can come beside another.
internal sealed class WatchedCall
{
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private (long Began, TimeSpan Length) _longestSilence;
    private long _lastProgress;
    private int _reports;
    private long _endedAt;

    public long Began { get; } = Stopwatch.GetTimestamp();

    public int Reports => Volatile.Read(ref _reports);

    // 0 before the first report.
    public long LastProgress => Volatile.Read(ref _lastProgress);

    // The longest time without a report, from the beginning of the call to its end.
    public (long Began, TimeSpan Length) LongestSilence
    {
        get
        {
            lock (_gate)
            {
                return _longestSilence;
            }
        }
    }

    public long EndedAt => Volatile.Read(ref _endedAt);

    public Task Ended => _ended.Task;

    // What the call reported; null while it runs and when it succeeded.
    public Exception? Failure { get; private set; }

    public void Report()
    {
        lock (_gate)
        {
            Volatile.Write(ref _lastProgress, EndSilence());
        }

        Interlocked.Increment(ref _reports);
    }

    public void End(Exception? failure)
    {
        Failure = failure;
        lock (_gate)
        {
            Volatile.Write(ref _endedAt, EndSilence());
        }

        _ended.TrySetResult();
    }

    // Under the gate: a silence ends now, which is returned.
    private long EndSilence()
    {
        var now = Stopwatch.GetTimestamp();
        var began = Math.Max(Began, _lastProgress);
        var length = Stopwatch.GetElapsedTime(began, now);
        if (length > _longestSilence.Length)
        {
            _longestSilence = (began, length);
        }

        return now;
    }
}
