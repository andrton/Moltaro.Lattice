using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests;

// A wait for work that reports its progress, bounded by the time between two reports, not by the whole
// work: the work may take as long as it needs while it makes progress, and the wait fails with a
// TimeoutException when TestWait.Bound passes after the last report, or after the start of the wait when
// none came. The message names what stopped making progress and how far it came, in the words the caller
// gives. What the work itself ends with, its own TimeoutException included, passes unchanged. The time is
// the TimeProvider given, so that a test can drive it. The lock pairs the time of the last report with
// its notification.
internal sealed class ProgressWait(TimeProvider time, string progressing, string steps)
{
    private readonly Lock _lock = new();

    private TaskCompletionSource _advanced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _reportedAt = time.GetTimestamp();
    private int _completed;

    // Records that the work has completed this many steps.
    public void Report(int completed)
    {
        lock (_lock)
        {
            _completed = completed;
            _reportedAt = time.GetTimestamp();
            _advanced.SetResult();
            _advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public async Task<T> ForAsync<T>(Task<T> work)
    {
        await ForAsync((Task)work);

        return await work;
    }

    public async Task ForAsync(Task work)
    {
        while (!work.IsCompleted)
        {
            Task advanced;
            TimeSpan remaining;
            int completed;

            lock (_lock)
            {
                advanced = _advanced.Task;
                remaining = Bound - time.GetElapsedTime(_reportedAt);
                completed = _completed;
            }

            if (remaining <= TimeSpan.Zero)
            {
                if (!advanced.IsCompleted && !work.IsCompleted)
                {
                    throw new TimeoutException($"{progressing} stopped making progress after {completed} {steps}.");
                }

                continue;
            }

            try
            {
                // WaitAsync truncates to whole milliseconds. A positive remainder must arm a timer.
                var delay = TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds));
                await Task.WhenAny(work, advanced).WaitAsync(delay, time);
            }
            catch (TimeoutException)
            {
                // A report or the end of the work may have come before the timer's notification was observed.
            }
        }

        await work;
    }
}
