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
// waits. Its own cost is measured beside the figures: how late each wake-up came after its scheduled
// start (WakeUpLateness), and the processor time of the stream's thread outside its operations. That
// lateness is inside the latency of the operation the wake-up issued, which is timed from its scheduled
// start. The processor time of the thread is read before the wait, so that the read of a stream that
// sleeps falls before the scheduled start and is in no latency; a stream that reaches an operation late
// does not sleep, and then the read is inside that operation's latency, with the rest of the stream's
// lateness. The processor time of the sleep and the wake-up is thereby counted with the operation, and
// the processor time of the issuing leaves it out.
//
// The lock of the loop orders the offers, the records and the end, so that no operation is offered after
// the end without being recorded; it is held for the few instructions of the recorder, never across an
// operation. The recorder takes its own lock inside it, and never calls back: the loop's lock is always
// taken first.
internal sealed class OpenLoop
{
    private readonly Lock _gate = new();

    private readonly LatencyRecorder _recorder;

    private readonly long _start;

    private readonly TimeSpan _warmUp;

    private readonly TimeSpan _end;

    // Under the lock: the wake-ups of every stream that has stopped.
    private readonly WakeUpLateness _lateness = new();

    private bool _ended;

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
        var lateness = new WakeUpLateness();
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
                var untimed = MonotonicClock.ThreadTime();
                Wait(scheduled);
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

            var before = MonotonicClock.ThreadTime();

            if (Wait(scheduled) is { } late)
            {
                lateness.Add(late);
            }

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
            _lateness.Merge(lateness);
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
    // wake-ups and their processor time outside their operations and the waits before them over the whole
    // run, the warm-up included.
    public IssuingOverhead Overhead(TimeSpan runTime)
    {
        lock (_gate)
        {
            return new IssuingOverhead(_lateness.Count, _lateness.Rank(50), _lateness.Rank(99), _lateness.Maximum,
                TimeSpan.FromTicks(_issuingNanoseconds / 100), runTime);
        }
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
