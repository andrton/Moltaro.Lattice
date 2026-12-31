using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Writes.Calls;

// One call to the session of the store. It runs on a thread of the pool, so that a provider that blocks holds up nothing
// else, and its caller waits until it ends or is given up (docs/design/milestone-1-engine-contract.md, "How a failure of
// the store ends"). The lock protects the timer and what has happened to the call; the provider, the token and the caller
// go on outside it. Given up, the call holds its session and what it was lent, and nothing else of the engine.
internal abstract class SessionCall<T> : IThreadPoolWorkItem
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource<T> _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Never disposed: it has no timer and no link, and the provider may use the token of a call given up at any time.
    private readonly CancellationTokenSource _token = new();

    // Set by StartAsync.
    private TimeSpan _timeout;
    private AttemptProgress _progress = null!;
    private Action? _before;

    // Under _gate, the timer with it: since when the call is waited for, in its attempt or in the one more after it.
    private ITimer _timer = null!;
    private CancellationTokenRegistration _bound;
    private StoreRecovery? _window;
    private long _since;

    // Under _gate, each set once: the provider is being called, the attempt has ended, and the caller waits no longer.
    private bool _begun;
    private bool _over;
    private bool _told;

    // Whether what the call was lent can still be on its way to the store once its token has fired. Such a call is given up
    // then. Any other returns at its token, and a provider that breaks this duty is waited for one more attempt.
    protected virtual bool OutlastsToken => false;

    protected virtual bool ChangesStore => false;

    // Whether the store has said something with the failure: it refused the call, and nothing of it took effect.
    protected virtual bool IsAnswer(Exception failure) => failure is LatticeException { Error: LatticeErrorEnum.Unavailable };

    // Arms the attempt, which ends once the timeout passes without a progress or the bound fires, and hands the call to the
    // pool. The window begins with the end of the attempt. before runs on the thread of the pool, for the tests of the engine.
    public Task<T> StartAsync(TimeSpan timeout, AttemptProgress progress, StoreRecovery? window, CancellationToken bound, Action? before)
    {
        lock (_gate)
        {
            _timeout = timeout;
            _progress = progress;
            _window = window;
            _before = before;
            _since = progress.Time.GetTimestamp();
            using (ExecutionContext.SuppressFlow())
            {
                _timer = progress.Time.CreateTimer(static state => ((SessionCall<T>)state!).Expire(), this, PeerDeadline.TimerDelay(timeout),
                    Timeout.InfiniteTimeSpan);
            }

            // A bound that has fired already ends the attempt here, on this thread, which holds the lock.
            _bound = bound.UnsafeRegister(static state => ((SessionCall<T>)state!).EndAtBound(), this);
        }

        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        return _outcome.Task;
    }

    void IThreadPoolWorkItem.Execute() => _ = RunAsync();

    protected abstract ValueTask<T> MakeAsync(CancellationToken cancellationToken);

    // Once: the call has ended, or it is never made.
    protected virtual void LetGo()
    {
    }

    // The provider has failed the call, also one that was given up, after what it was lent has gone back.
    protected virtual void Failed(Exception failure)
    {
    }

    // The store has taken more of the call; for the provider, on any thread. A report after the end of the attempt is none: it
    // prolongs no attempt and ends no silence.
    protected void Report()
    {
        lock (_gate)
        {
            if (!_over && !_told)
            {
                _window?.Hear();
                _progress.Report();
            }
        }
    }

    private async Task RunAsync()
    {
        _before?.Invoke();
        if (!TryBegin())
        {
            return;
        }

        T result = default!;
        Exception? failure = null;
        try
        {
            result = await MakeAsync(_token.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }

        LetGo();
        if (failure is not null)
        {
            Failed(failure);
        }

        End(result, failure);
    }

    // A call that was given up before it began is never made.
    private bool TryBegin()
    {
        lock (_gate)
        {
            _begun = !_told;
            return _begun;
        }
    }

    // The provider has returned. The caller of a call that was given up gets no second outcome.
    private void End(T result, Exception? failure)
    {
        lock (_gate)
        {
            if (_told)
            {
                return;
            }

            if (failure is null || IsAnswer(failure))
            {
                _window?.Hear();
            }
            else
            {
                _window?.Miss();
            }

            StopWaiting();
            if (failure is null)
            {
                _progress.Report();
            }
        }

        if (failure is null)
        {
            _outcome.SetResult(result);
        }
        else
        {
            _outcome.SetException(failure);
        }
    }

    // The timer. It reads the last progress when it falls due and arms itself again for what is left, so that a report
    // changes no timer.
    private void Expire()
    {
        bool givenUp;
        lock (_gate)
        {
            if (_told)
            {
                return;
            }

            var left = _timeout - _progress.Time.GetElapsedTime(_over ? _since : Math.Max(_since, _progress.Last));
            if (left > TimeSpan.Zero)
            {
                _timer.Change(PeerDeadline.TimerDelay(left), Timeout.InfiniteTimeSpan);
                return;
            }

            givenUp = EndWait();
        }

        TellEnd(givenUp);
    }

    private void EndAtBound()
    {
        bool givenUp;
        lock (_gate)
        {
            if (_told || _over)
            {
                return;
            }

            givenUp = EndWait();
        }

        TellEnd(givenUp);
    }

    // Under the lock: the attempt has ended, and the window begins, or the one more attempt has. True when the call is given
    // up now.
    private bool EndWait()
    {
        if (!_over)
        {
            _over = true;
            _window?.Miss();
            if (_begun && !OutlastsToken)
            {
                _since = _progress.Time.GetTimestamp();
                _timer.Change(PeerDeadline.TimerDelay(_timeout), Timeout.InfiniteTimeSpan);
                return false;
            }
        }

        StopWaiting();
        return true;
    }

    // Under the lock.
    private void StopWaiting()
    {
        _told = true;
        _window = null;
        _timer.Dispose();
        _bound.Unregister();
        _bound = default;
    }

    // After the lock. The token has fired when the caller goes on, whose next call may begin only then. What the provider does
    // at its token runs on another thread, which it may block, as Npgsql does while it sends its cancel request.
    private void TellEnd(bool givenUp)
    {
        _ = EndTokenAsync();
        if (!givenUp)
        {
            return;
        }

        if (!_begun)
        {
            LetGo();
        }

        _outcome.SetException(FailureOfGivenUp());
    }

    // What a callback of the provider throws reaches nobody, also not as an exception that nobody observed.
    private async Task EndTokenAsync() => await _token.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    // As the provider tells a call that its token cut (ILatticePersistenceSession): one that changes the store may have taken
    // effect, unless it was never made.
    private Exception FailureOfGivenUp()
    {
        if (!ChangesStore)
        {
            return new OperationCanceledException("The store did not answer within the attempt.");
        }

        return _begun
            ? new TimeoutException("The store did not end the call within the attempt.")
            : new LatticeException(LatticeErrorEnum.LeadershipLost, "The call to the store was not made within the attempt.");
    }
}
