namespace Moltaro.Lattice.Replication;

// How long the sends of a master have waited for one child while its reading from that child pauses
// (docs/design/milestone-1-engine-contract.md, "A pause of the reading"). The count grows while both hold and falls at the
// same rate at any other time, to zero at the least; at the interval the connection is reset. The lock protects the count
// and the timer; the reset runs outside it.
internal sealed class ReadingPause(TimeProvider time, TimeSpan interval, Action reset) : IDisposable
{
    private readonly Lock _gate = new();
    private ITimer? _timer;
    private long? _since;
    private bool _sendWaits;

    // The count at _countedAt. It grows from there on while the reading pauses and a send waits (Grows), and falls otherwise.
    private TimeSpan _count;
    private long _countedAt = time.GetTimestamp();

    // When the reading began to pause, null while it does not: for the receiver, which alone changes it.
    public long? Since => _since;

    // Under the lock; the tests of the engine read it without.
    public bool Grows => _since is not null && _sendWaits;

    // The receiver: does nothing while the reading pauses already.
    public void Begin(long since)
    {
        lock (_gate)
        {
            if (_since is not null)
            {
                return;
            }

            Count();
            _since = since;
            _timer ??= PeerDeadline.CreateTimer(time, static state => ((ReadingPause)state!).Expire(), this);
            Arm();
        }
    }

    // The receiver, once the reading has caught up.
    public void End()
    {
        lock (_gate)
        {
            Count();
            _since = null;
            _timer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    // The sender: a send was not taken at once.
    public void BeginWait()
    {
        lock (_gate)
        {
            Count();
            _sendWaits = true;
            if (_since is not null)
            {
                Arm();
            }
        }
    }

    public void EndWait()
    {
        lock (_gate)
        {
            Count();
            _sendWaits = false;
        }
    }

    // Under the lock: brings the count up to now.
    private void Count()
    {
        var now = time.GetTimestamp();
        var elapsed = time.GetElapsedTime(_countedAt, now);
        _countedAt = now;
        if (Grows)
        {
            _count += elapsed;
        }
        else
        {
            _count = elapsed < _count ? _count - elapsed : TimeSpan.Zero;
        }
    }

    // Under the lock, right after Count.
    private void Arm() => _timer!.Change(_count < interval ? interval - _count : TimeSpan.Zero, Timeout.InfiniteTimeSpan);

    private void Expire()
    {
        lock (_gate)
        {
            // The count does not grow: what makes it grow again arms the timer.
            if (!Grows)
            {
                return;
            }

            Count();
            if (_count < interval)
            {
                Arm();
                return;
            }
        }

        reset();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _since = null;
            _timer?.Dispose();
        }
    }
}
