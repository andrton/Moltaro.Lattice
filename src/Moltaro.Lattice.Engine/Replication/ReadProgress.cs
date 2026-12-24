using System.Net.Sockets;

namespace Moltaro.Lattice.Replication;

// How long a reader may wait for its peer (docs/design/milestone-1-engine-contract.md, "Waiting"): for the next byte, so
// that the time counts only while it waits and each byte read starts it again, or for one whole frame, so that the time
// counts from its first read until the frame is there. At the timeout the timer cancels the posted receive, and the
// reader decides when that receive ends (ReadsOnAsync). The lock guards the wait and the source the timer cancels.
internal sealed class ReadProgress : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private readonly bool _wholeFrame;
    private readonly CancellationToken _ending;
    private readonly Action? _beforeRead;
    private readonly Func<CancellationToken, ValueTask>? _beforeTake;
    private readonly Func<Socket, ValueTask>? _beforeDecision;
    private readonly ITimer _timer;
    private readonly CancellationTokenRegistration _endingRegistration;

    // The source of the posted receive: the timeout and the end of the reading cancel it. A wait after a timeout the
    // reader read on from takes a new one. It is cancelled outside the lock, and holds no timer, so it is never disposed.
    private CancellationTokenSource _receive = new();

    // Since when the current wait counts, while the reader waits for bytes.
    private long _since;
    private bool _waiting;

    // A reading on the clock given, until the token ends, for the next byte or for one whole frame. The hooks are for
    // the tests of the engine: before each socket read, after a read that returned bytes and before they are taken, and
    // before the decision at the timeout.
    public ReadProgress(TimeProvider time, TimeSpan timeout, CancellationToken ending, Action? beforeRead = null,
        Func<CancellationToken, ValueTask>? beforeTake = null, Func<Socket, ValueTask>? beforeDecision = null,
        bool wholeFrame = false)
    {
        _time = time;
        _timeout = timeout;
        _wholeFrame = wholeFrame;
        _ending = ending;
        _beforeRead = beforeRead;
        _beforeTake = beforeTake;
        _beforeDecision = beforeDecision;
        _timer = PeerDeadline.CreateTimer(time, static state => ((ReadProgress)state!).Expire(), this);
        _endingRegistration = ending.UnsafeRegister(static state => ((ReadProgress)state!).End(), this);
    }

    // Before each socket receive: the wait counts from now unless it already does, the timer is armed for what is left
    // of it, and the token of the receive is returned.
    public CancellationToken Wait()
    {
        CancellationToken token;

        lock (_gate)
        {
            var now = _time.GetTimestamp();
            if (!_waiting)
            {
                _since = now;
                _waiting = true;
            }

            if (_receive.IsCancellationRequested && !_ending.IsCancellationRequested)
            {
                _receive = new CancellationTokenSource();
            }

            _timer.Change(PeerDeadline.TimerDelay(_timeout - _time.GetElapsedTime(_since, now)), Timeout.InfiniteTimeSpan);
            token = _receive.Token;
        }

        _beforeRead?.Invoke();

        return token;
    }

    // After a socket receive that returned bytes, before the reader takes them.
    public ValueTask ArrivedAsync()
    {
        lock (_gate)
        {
            BytesCame();
        }

        return _beforeTake?.Invoke(_ending) ?? ValueTask.CompletedTask;
    }

    // Once the timeout has ended the posted receive: true when the reader reads on, because the next receive would
    // return at once, with bytes, the end or a reset, or because the receive was a later wait than the one that timed
    // out; false when the time of its wait is up. Not Available: on Windows it was seen at 0 while bytes waited.
    public async ValueTask<bool> ReadsOnAsync(Socket socket)
    {
        if (_beforeDecision is not null)
        {
            await _beforeDecision(socket).ConfigureAwait(false);
        }

        var returnsAtOnce = socket.Poll(0, SelectMode.SelectRead);

        lock (_gate)
        {
            if (returnsAtOnce)
            {
                BytesCame();

                return true;
            }

            return _time.GetElapsedTime(_since) < _timeout;
        }
    }

    // When the reader has its frame or stops: no wait counts, and the timer rests.
    public void Stop()
    {
        lock (_gate)
        {
            _waiting = false;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _endingRegistration.DisposeAsync().ConfigureAwait(false);
        await _timer.DisposeAsync().ConfigureAwait(false);
    }

    // Under the lock: the wait for a byte ends, so the time until the next one does not count. The wait for a whole frame
    // goes on until Stop, whatever part of the frame came.
    private void BytesCame()
    {
        if (!_wholeFrame)
        {
            _waiting = false;
        }
    }

    // The timer may wake early or for an earlier wait: the clock decides, and what is left arms it again.
    private void Expire()
    {
        CancellationTokenSource receive;

        lock (_gate)
        {
            if (!_waiting)
            {
                return;
            }

            var left = _timeout - _time.GetElapsedTime(_since);
            if (left > TimeSpan.Zero)
            {
                _timer.Change(PeerDeadline.TimerDelay(left), Timeout.InfiniteTimeSpan);

                return;
            }

            receive = _receive;
        }

        receive.Cancel();
    }

    private void End()
    {
        CancellationTokenSource receive;

        lock (_gate)
        {
            receive = _receive;
        }

        receive.Cancel();
    }
}
