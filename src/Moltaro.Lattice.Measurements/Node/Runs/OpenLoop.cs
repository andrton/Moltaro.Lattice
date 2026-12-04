using System.Diagnostics;
using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Measurements.Node.Runs;

// The open-loop issue of a timed run: each stream issues its operations on a schedule of its own, the
// k-th at its first start plus k intervals, whether the one before has ended or not, so that a slow
// operation delays the ones after it and its delay is in their latency, measured from the scheduled
// start. An operation scheduled before the warm-up ends runs untimed. An operation is offered when its
// stream reaches it; a stream that is late reaches its operations late and offers them with their
// scheduled starts. End closes the run at its end: what is in flight then is uncertain (LatencyRecorder),
// an end recorded after it is dropped, and the operations a late stream had not reached by then are
// offered and recorded as uncertain, without running, with the time from their scheduled start to the end.
// One lock orders the offers, the records and the end, so that no operation is offered after the end
// without being recorded; it is held for the few instructions of the recorder, never across an operation.
internal sealed class OpenLoop
{
    // A stream sleeps until this much before a scheduled start and yields its processor after that, since
    // a sleep of the operating system may overshoot by a scheduling quantum.
    private static readonly TimeSpan SleepMargin = TimeSpan.FromMilliseconds(2);

    private readonly Lock _gate = new();

    private readonly LatencyRecorder _recorder;

    private readonly Stopwatch _clock;

    private readonly TimeSpan _warmUp;

    private readonly TimeSpan _end;

    private bool _ended;

    // A run on the clock given that is timed from the end of the warm-up to its end, both as times of the
    // clock.
    public OpenLoop(LatencyRecorder recorder, Stopwatch clock, TimeSpan warmUp, TimeSpan end)
    {
        _recorder = recorder;
        _clock = clock;
        _warmUp = warmUp;
        _end = end;
    }

    // On the thread of the stream: issues the operations that next gives, the k-th at first plus k
    // intervals, until the first one scheduled at the end or later. An operation returns how it ended.
    public void Issue(TimeSpan first, TimeSpan interval, Func<long, (LatencyClassEnum Class, Func<OperationOutcomeEnum> Operation)> next)
    {
        for (var k = 0L; ; k++)
        {
            var scheduled = first + TimeSpan.FromTicks(interval.Ticks * k);

            if (scheduled >= _end)
            {
                return;
            }

            var (latencyClass, operation) = next(k);

            if (scheduled < _warmUp)
            {
                Wait(scheduled);
                operation();
                continue;
            }

            long ticket;

            lock (_gate)
            {
                ticket = _recorder.Offer(latencyClass, scheduled);

                if (_ended)
                {
                    _recorder.Record(ticket, OperationOutcomeEnum.Uncertain, _end);
                    continue;
                }
            }

            Wait(scheduled);

            var outcome = operation();
            var ended = _clock.Elapsed;

            lock (_gate)
            {
                if (!_ended)
                {
                    _recorder.Record(ticket, outcome, ended);
                }
            }
        }
    }

    // Waits until the end of the run and closes it.
    public void End()
    {
        Wait(_end);

        lock (_gate)
        {
            _ended = true;
            _recorder.EndRun(_end);
        }
    }

    private void Wait(TimeSpan due)
    {
        while (true)
        {
            var remaining = due - _clock.Elapsed;

            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            if (remaining > SleepMargin)
            {
                Thread.Sleep(remaining - SleepMargin);
            }
            else
            {
                Thread.Yield();
            }
        }
    }
}
