using Moltaro.Lattice.Measurements.Report;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Measurements.Node.Runs;

// The open-loop issue of a timed run: each stream issues its operations on a schedule of its own, the
// k-th at its first start plus k intervals, whether the one before has ended or not, so that a slow
// operation delays the ones after it and its delay is in their latency, measured from the scheduled
// start. An operation scheduled before the warm-up ends runs untimed. An operation is offered when its
// stream reaches it; a stream that is late reaches its operations late and offers them with their
// scheduled starts. End closes the run at its end: what is in flight then is uncertain (LatencyRecorder),
// an end recorded after it is dropped, and the operations a late stream had not reached by then are
// offered and recorded as uncertain, without running, with the time from their scheduled start to the end.
//
// A stream sleeps to each scheduled start on the monotonic clock (MonotonicClock), with the least timer
// slack, and never spins, so that issuing takes no processor of the container from the engine while it
// waits. Its own cost is
// measured beside the figures: how late each wake-up came after its scheduled start, and the processor
// time of the stream's thread outside its operations. The processor time of an operation is read after
// the stream woke, so each timed latency holds the one read of that clock that precedes the operation.
//
// The lock of the loop orders the offers, the records and the end, so that no operation is offered after
// the end without being recorded; it is held for the few instructions of the recorder, never across an
// operation. The recorder takes its own lock inside it, and never calls back: the loop's lock is always
// taken first.
internal sealed class OpenLoop
{
    // The lateness of the wake-ups is counted in buckets of one microsecond up to this many; a later
    // wake-up falls in the last bucket, and the exact maximum is kept apart.
    private const int LatenessBuckets = 10_000;

    private readonly Lock _gate = new();

    private readonly LatencyRecorder _recorder;

    private readonly long _start;

    private readonly TimeSpan _warmUp;

    private readonly TimeSpan _end;

    // Under the lock: the wake-ups of every stream that has stopped, by lateness in microseconds.
    private readonly long[] _lateness = new long[LatenessBuckets + 1];

    private bool _ended;

    private long _wakeUps;

    private long _latestWakeUp;

    private long _issuingNanoseconds;

    // A run whose times are counted from the time of the monotonic clock given, in nanoseconds, timed from
    // the end of the warm-up to its end.
    public OpenLoop(LatencyRecorder recorder, long start, TimeSpan warmUp, TimeSpan end)
    {
        _recorder = recorder;
        _start = start;
        _warmUp = warmUp;
        _end = end;
    }

    // The time of the run now.
    public TimeSpan Elapsed => TimeSpan.FromTicks((MonotonicClock.Now() - _start) / 100);

    // On the thread of the stream: issues the operations that next gives, the k-th at first plus k
    // intervals, until the first one scheduled at the end or later. An operation returns how it ended.
    public void Issue(TimeSpan first, TimeSpan interval, Func<long, (LatencyClassEnum Class, ReadClassEnum? Read, Func<OperationOutcomeEnum> Operation)> next)
    {
        var lateness = new long[LatenessBuckets + 1];
        var wakeUps = 0L;
        var latest = 0L;
        var inOperations = 0L;
        var threadStart = MonotonicClock.ThreadTime();

        MonotonicClock.TightenTimerSlack();

        for (var k = 0L; ; k++)
        {
            var scheduled = first + TimeSpan.FromTicks(interval.Ticks * k);

            if (scheduled >= _end)
            {
                break;
            }

            var (latencyClass, read, operation) = next(k);

            if (scheduled < _warmUp)
            {
                Wait(scheduled);

                var untimed = MonotonicClock.ThreadTime();
                operation();
                inOperations += MonotonicClock.ThreadTime() - untimed;
                continue;
            }

            long ticket;

            lock (_gate)
            {
                ticket = read is { } readClass ? _recorder.Offer(readClass, scheduled) : _recorder.Offer(latencyClass, scheduled);

                if (_ended)
                {
                    _recorder.Record(ticket, OperationOutcomeEnum.Uncertain, _end);
                    continue;
                }
            }

            if (Wait(scheduled) is { } late)
            {
                wakeUps++;
                latest = Math.Max(latest, late);
                lateness[(int)Math.Min(late / 1_000, LatenessBuckets)]++;
            }

            var before = MonotonicClock.ThreadTime();
            var outcome = operation();
            var ended = Elapsed;

            inOperations += MonotonicClock.ThreadTime() - before;

            lock (_gate)
            {
                if (!_ended)
                {
                    _recorder.Record(ticket, outcome, ended);
                }
            }
        }

        var issuing = MonotonicClock.ThreadTime() - threadStart - inOperations;

        lock (_gate)
        {
            for (var bucket = 0; bucket <= LatenessBuckets; bucket++)
            {
                _lateness[bucket] += lateness[bucket];
            }

            _wakeUps += wakeUps;
            _latestWakeUp = Math.Max(_latestWakeUp, latest);
            _issuingNanoseconds += issuing;
        }
    }

    // Waits until the end of the run and closes it.
    public void End()
    {
        MonotonicClock.TightenTimerSlack();
        Wait(_end);

        lock (_gate)
        {
            _ended = true;
            _recorder.EndRun(_end);
        }
    }

    // The overhead of the streams that have stopped, over the run time given: the lateness of their timed
    // wake-ups and their processor time outside their operations over the whole run, the warm-up
    // included.
    public IssuingOverhead Overhead(TimeSpan runTime)
    {
        lock (_gate)
        {
            return new IssuingOverhead(_wakeUps, Rank(50), Rank(99), TimeSpan.FromTicks(_latestWakeUp / 100),
                TimeSpan.FromTicks(_issuingNanoseconds / 100), runTime);
        }
    }

    // Under the lock: the nearest rank of the lateness, to the microsecond.
    private TimeSpan Rank(int percent)
    {
        if (_wakeUps == 0)
        {
            return TimeSpan.Zero;
        }

        var rank = (_wakeUps * percent + 99) / 100;
        var counted = 0L;

        for (var bucket = 0; bucket <= LatenessBuckets; bucket++)
        {
            counted += _lateness[bucket];

            if (counted >= rank)
            {
                return TimeSpan.FromMicroseconds(bucket);
            }
        }

        return TimeSpan.FromMicroseconds(LatenessBuckets);
    }

    // Sleeps until the time of the run given. Returns how late, in nanoseconds, the thread woke after it,
    // or null when the time had passed before the stream reached it and the thread did not sleep.
    private long? Wait(TimeSpan due)
    {
        var dueTime = _start + due.Ticks * 100;

        if (MonotonicClock.Now() >= dueTime)
        {
            return null;
        }

        MonotonicClock.SleepUntil(dueTime);

        return MonotonicClock.Now() - dueTime;
    }
}
