namespace Moltaro.Lattice.Replication;

// A master gives each pending send a deadline, renewed by a positive socket write.
// Its listener uses a single deadline for draining all connections together.
// One reusable timer per owner. The lock protects only timing state. A notification
// can race progress, disposal or a later send, so recheck the current interval
// under the lock and reset outside it.
internal sealed class PeerDeadline(TimeProvider time, TimeSpan interval, Action reset, Func<long, bool>? graceExpired = null) : IDisposable
{
    private static readonly TimeSpan ShortestDelay = TimeSpan.FromMilliseconds(1);

    private readonly Lock _gate = new();
    private ITimer? _timer;
    private long _start;
    private bool _pending;
    private bool _suspended;

    // For the tests of the engine: from Suspend until Resume has armed the timer again.
    internal bool Rests
    {
        get
        {
            lock (_gate)
            {
                return _suspended;
            }
        }
    }

    // The delay of a timer, a timed wait or a token for the time left to a deadline: zero once the deadline has passed,
    // otherwise the time left and at least a millisecond. A timer may still wake early, by up to a millisecond on the
    // system clock, so whatever it wakes reads the clock and arms again by this rule; it never loops on zero waits.
    public static TimeSpan TimerDelay(TimeSpan left)
    {
        if (left <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return left < ShortestDelay ? ShortestDelay : left;
    }

    // Neither a publication nor the start of shutdown should retain the caller's
    // execution context while a peer is slow.
    public static ITimer CreateTimer(TimeProvider time, TimerCallback callback, object state)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return time.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    public void Start() => Start(time.GetTimestamp());

    public void Start(long startedAt)
    {
        lock (_gate)
        {
            _timer ??= CreateTimer(time, static state => ((PeerDeadline)state!).Expire(), this);
            _start = startedAt;
            _pending = true;
            Arm();
        }
    }

    // No time counts against a send, one that is pending or one that begins meanwhile, until Resume. The grace of the owner
    // counts on.
    public void Suspend()
    {
        lock (_gate)
        {
            _suspended = true;
        }
    }

    // A pending send has the whole interval from here on.
    public void Resume()
    {
        lock (_gate)
        {
            _suspended = false;
            if (_pending)
            {
                _start = time.GetTimestamp();
                Arm();
            }
        }
    }

    // Timer creation or registration itself can consume the interval.
    private void Arm()
    {
        if (_suspended)
        {
            return;
        }

        var left = interval - time.GetElapsedTime(_start);
        _timer!.Change(TimerDelay(left), Timeout.InfiniteTimeSpan);
    }

    // Check admission after any suspension and before handing bytes to the socket.
    // The listener's grace period can predate even the first byte of this send.
    public void Admit() => Check(progress: false, more: false);

    public void Progress(bool more) => Check(progress: true, more);

    private void Check(bool progress, bool more)
    {
        lock (_gate)
        {
            var now = time.GetTimestamp();
            if (_pending && (_suspended || time.GetElapsedTime(_start, now) < interval) && graceExpired?.Invoke(now) != true)
            {
                if (progress)
                {
                    _pending = more;
                    if (more)
                    {
                        _start = now;
                        Arm();
                    }
                    else
                    {
                        _timer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    }
                }

                return;
            }

            _pending = false;
        }

        reset();
        throw new TimeoutException("The child did not take delivery in time.");
    }

    private void Expire()
    {
        lock (_gate)
        {
            if (!_pending || _suspended)
            {
                return;
            }

            var left = interval - time.GetElapsedTime(_start);
            if (left > TimeSpan.Zero)
            {
                _timer!.Change(TimerDelay(left), Timeout.InfiniteTimeSpan);
                return;
            }

            _pending = false;
        }

        reset();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _pending = false;
            _timer?.Dispose();
        }
    }
}
