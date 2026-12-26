using System.Diagnostics;
using Moltaro.Lattice.Measurements.Scenarios.Data;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// One writer on a thread of its own, from its making to its Dispose: it replaces the users in turn, 48
// singles and then a batch of two. Paced to the changes a second it was last given, it submits each write
// when it is due without waiting for the earlier ones, so that as many are in flight as the pace needs; at
// zero it awaits each write before the next. A new pace counts from the moment it is given.
internal sealed class UserWriter : IDisposable
{
    // Of every 50 changes, 48 single replaces and one batch of two.
    private const int SinglesPerBatch = 48;

    private readonly Thread _thread;

    private readonly Queue<Task> _inFlight = [];

    private volatile int _rate;

    private volatile bool _stopping;

    public UserWriter(UserDatabase users, int rate)
    {
        _rate = rate;
        _thread = new Thread(() =>
        {
            var paced = -1;
            var started = 0L;
            var changes = 0L;

            for (var unit = 0L; !_stopping; unit++)
            {
                var perSecond = _rate;

                if (perSecond != paced)
                {
                    paced = perSecond;
                    started = Stopwatch.GetTimestamp();
                    changes = 0;
                }

                if (perSecond > 0)
                {
                    var due = TimeSpan.FromSeconds((double)changes / perSecond);
                    var wait = due - Stopwatch.GetElapsedTime(started);

                    if (wait > TimeSpan.Zero)
                    {
                        Thread.Sleep(wait);
                    }
                }

                var batch = unit % (SinglesPerBatch + 1) == SinglesPerBatch;
                var write = batch ? users.ReplaceNextTwoAsync() : users.ReplaceNextAsync();

                changes += batch ? 2 : 1;

                if (perSecond > 0)
                {
                    _inFlight.Enqueue(write);
                    Collect();
                }
                else
                {
                    write.GetAwaiter().GetResult();
                }
            }
        })
        {
            IsBackground = true,
            Name = "Writer",
        };

        _thread.Start();
    }

    public void Pace(int rate) => _rate = rate;

    public void Dispose()
    {
        _stopping = true;
        _thread.Join();

        if (!Task.WhenAll(_inFlight).Wait(DeliveryChecks.Bound))
        {
            throw new TimeoutException("The writes in flight did not end.");
        }
    }

    // Drops the oldest writes that ended, failing the writer with one that failed.
    private void Collect()
    {
        while (_inFlight.TryPeek(out var oldest) && oldest.IsCompleted)
        {
            _inFlight.Dequeue().GetAwaiter().GetResult();
        }
    }
}
