namespace Moltaro.Lattice.Engine.Writes;

// The deadline of one attempt on the store: its token ends once the timeout passes on the clock of the progress without
// a report from its start on, or once the bound ends (SessionCancellation). A report costs no change of the timer: the
// timer reads the last progress when it falls due and arms itself again for what is left. The lock protects only the
// timer; the token is cancelled outside it, on the timer's thread.
internal sealed class AttemptDeadline : IDisposable
{
    private readonly Lock _gate = new();
    private readonly TimeSpan _timeout;
    private readonly AttemptProgress _progress;
    private readonly long _started;
    private readonly SessionCancellation _ended;
    private readonly ITimer _timer;
    private bool _disposed;

    public AttemptDeadline(TimeSpan timeout, AttemptProgress progress, CancellationToken bound)
    {
        _timeout = timeout;
        _progress = progress;
        _started = progress.Time.GetTimestamp();
        _ended = new SessionCancellation(bound);
        using (ExecutionContext.SuppressFlow())
        {
            _timer = progress.Time.CreateTimer(static state => ((AttemptDeadline)state!).Expire(), this, timeout,
                Timeout.InfiniteTimeSpan);
        }
    }

    public CancellationToken Token => _ended.Token;

    private void Expire()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var left = _timeout - _progress.Time.GetElapsedTime(Math.Max(_started, _progress.Last));
            if (left > TimeSpan.Zero)
            {
                _timer.Change(left, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        _ended.Cancel();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer.Dispose();
        }

        _ended.Dispose();
    }
}
