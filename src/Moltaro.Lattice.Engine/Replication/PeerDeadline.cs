namespace Moltaro.Lattice.Replication;

// A master gives each pending send a deadline, renewed by a positive socket write.
// Its listener uses a single deadline for draining all connections together.
// One reusable timer per owner. The lock protects only timing state. A notification
// can race progress, disposal or a later send, so recheck the current interval
// under the lock and reset outside it.
internal sealed class PeerDeadline(TimeProvider time, TimeSpan interval, Action reset, Func<long, bool>? graceExpired = null) : IDisposable
{
    private readonly Lock _gate = new();
    private ITimer? _timer;
    private long _start;
    private bool _pending;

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

    // Timer creation or registration itself can consume the interval.
    private void Arm()
    {
        var left = interval - time.GetElapsedTime(_start);
        _timer!.Change(left > TimeSpan.Zero ? left : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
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
            if (_pending && time.GetElapsedTime(_start, now) < interval && graceExpired?.Invoke(now) != true)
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
            if (!_pending)
            {
                return;
            }

            var left = interval - time.GetElapsedTime(_start);
            if (left > TimeSpan.Zero)
            {
                _timer!.Change(left, Timeout.InfiniteTimeSpan);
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
