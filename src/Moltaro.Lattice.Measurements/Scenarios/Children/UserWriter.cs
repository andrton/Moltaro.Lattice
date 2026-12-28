using System.Diagnostics;
using Moltaro.Lattice.Measurements.Scenarios.Data;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// One writer on a thread of its own, from its making to its Dispose: it replaces the users in turn, or
// those of its place among several writers, 48 singles and then a batch of two. Paced to the changes a
// second it was last given, it submits each write when it is due without waiting for the earlier ones, so
// that as many are in flight as the pace needs, up to the most that are kept: beyond them the master is too
// slow for the pace. At zero it awaits each write before the next. A new pace counts from the moment it is
// given.
internal sealed class UserWriter : IDisposable
{
    // Of every 50 changes, 48 single replaces and one batch of two.
    private const int SinglesPerBatch = 48;

    private const int MostInFlight = 2_000;

    private readonly Thread _thread;

    private readonly Queue<(Task Write, int Changes)> _inFlight = [];

    private long _changes;

    private volatile int _rate;

    private volatile bool _stopping;

    // The writer of the index given, from 0, among as many as count says, which share the users.
    public UserWriter(UserDatabase users, int rate, int index = 0, int count = 1)
    {
        _rate = rate;
        _thread = new Thread(() =>
        {
            var place = index;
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
                var write = batch ? users.ReplaceTwoAsync(place, place + count) : users.ReplaceAsync(place);
                var written = batch ? 2 : 1;

                place += written * count;
                changes += written;
                _inFlight.Enqueue((write, written));
                Collect(perSecond > 0 ? MostInFlight : 0);
            }
        })
        {
            IsBackground = true,
            Name = "Writer",
        };

        _thread.Start();
    }

    // The changes whose writes have ended.
    public long Changes => Volatile.Read(ref _changes);

    public void Pace(int rate) => _rate = rate;

    public void Dispose()
    {
        _stopping = true;
        _thread.Join();

        if (!Task.WhenAll(_inFlight.Select(written => written.Write)).Wait(DeliveryChecks.Bound))
        {
            throw new TimeoutException("The writes in flight did not end.");
        }
    }

    // Drops the oldest writes that ended, failing the writer with one that failed, and waits for those above the most
    // to keep.
    private void Collect(int most)
    {
        while (_inFlight.TryPeek(out var oldest) && (oldest.Write.IsCompleted || _inFlight.Count > most))
        {
            oldest.Write.GetAwaiter().GetResult();
            _inFlight.Dequeue();
            Volatile.Write(ref _changes, _changes + oldest.Changes);
        }
    }
}
