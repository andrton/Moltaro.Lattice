namespace Moltaro.Lattice.Replication;

// A master gives each pending send a deadline, renewed by a positive socket write.
// Its listener uses a single deadline for draining all connections together.
// One reusable timer per owner. The lock protects only timing state. A notification
// can race progress, disposal or a later send, so recheck the current interval
// under the lock and reset outside it.
internal sealed class PeerDeadline(TimeProvider time, TimeSpan interval, Action reset) : IDisposable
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

    public void Start()
    {
        lock (_gate)
        {
            _timer ??= CreateTimer(time, static state => ((PeerDeadline)state!).Expire(), this);
            _start = time.GetTimestamp();
            _pending = true;
            _timer.Change(interval, Timeout.InfiniteTimeSpan);
        }
    }

    // A delayed callback cannot make a late send count as progress.
    public void Progress(bool more)
    {
        lock (_gate)
        {
            var now = time.GetTimestamp();
            if (_pending && time.GetElapsedTime(_start, now) < interval)
            {
                _pending = more;
                _start = now;
                _timer!.Change(more ? interval : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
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
