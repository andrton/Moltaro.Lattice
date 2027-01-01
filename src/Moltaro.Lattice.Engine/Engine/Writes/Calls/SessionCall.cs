using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Writes.Calls;

// One call to the session of the store. It is made on a thread on which nobody waits (StoreRun, or the pool), so that a
// provider that blocks stops nothing else, and its caller waits until it ends or is given up
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends"). The lock protects the timer and what has
// happened to the call; the provider, the token and the caller go on outside it. Given up, the call holds its session and
// what it was lent, and nothing else of the engine.
internal abstract class SessionCall<T> : IThreadPoolWorkItem
{
    private readonly Lock _gate = new();

    // The caller goes on inside its completion: see End and HandOver for the thread.
    private readonly TaskCompletionSource<T> _outcome = new();

    // Never disposed: it has no timer and no link, and the provider may use the token of a call given up at any time.
    private readonly CancellationTokenSource _token = new();

    // Set by StartAsync.
    private TimeSpan _timeout;
    private AttemptProgress _progress = null!;
    private StoreRun? _run;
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

    // Arms the attempt, which ends once the timeout passes without a progress or the bound fires, and gives the call to the
    // run of its caller, or to the pool when there is none. The window begins with the end of the attempt. before runs on the
    // thread that makes the call, for the tests of the engine.
    public Task<T> StartAsync(TimeSpan timeout, AttemptProgress progress, StoreRecovery? window, CancellationToken bound, StoreRun? run,
        Action? before)
    {
        lock (_gate)
        {
            _timeout = timeout;
            _progress = progress;
            _window = window;
            _run = run;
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

        if (run is null)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
        else
        {
            run.Start(this);
        }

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
        var atOnce = true;
        try
        {
            var making = MakeAsync(_token.Token);
            atOnce = making.IsCompleted;
            result = await making.ConfigureAwait(false);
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

        End(result, failure, atOnce);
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

    // The provider has returned, at once or later. The caller of a call that was given up gets no second outcome.
    private void End(T result, Exception? failure, bool atOnce)
    {
        bool late;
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

            late = _over;
            StopWaiting();
            if (failure is null)
            {
                _progress.Report();
            }
        }

        // The caller goes on here, unless the provider may have returned inside a callback of its token, which it would hold up,
        // or has returned inside the call: the calls of a provider that always does would nest without an end.
        if (late || atOnce)
        {
            HandOver(result, failure);
        }
        else
        {
            Tell(result, failure);
        }
    }

    private void HandOver(T result, Exception? failure) =>
        ThreadPool.UnsafeQueueUserWorkItem(static end => end.Call.Tell(end.Result, end.Failure), (Call: this, Result: result, Failure: failure),
            preferLocal: false);

    // The caller goes on, on this thread.
    private void Tell(T result, Exception? failure)
    {
        if (_run is null)
        {
            Complete();
        }
        else
        {
            _run.GoOn(Complete);
        }

        void Complete()
        {
            if (failure is null)
            {
                _outcome.SetResult(result);
            }
            else
            {
                _outcome.SetException(failure);
            }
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

            givenUp = EndWait(isSilence: true);
        }

        TellEnd(givenUp);
    }

    // Nobody has asked the store when the bound cuts the call before it was made, so that is no silence. A call that had no
    // thread for its whole attempt ends by the timer, and that is one: otherwise a master in a process without a free thread
    // would answer from old data for longer than it promises.
    private void EndAtBound()
    {
        bool givenUp;
        lock (_gate)
        {
            if (_told || _over)
            {
                return;
            }

            givenUp = EndWait(isSilence: _begun);
        }

        TellEnd(givenUp);
    }

    // Under the lock: the attempt has ended, and the window begins when the store was silent in it, or the one more attempt
    // has. True when the call is given up now.
    private bool EndWait(bool isSilence)
    {
        if (!_over)
        {
            _over = true;
            if (isSilence)
            {
                _window?.Miss();
            }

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

    // After the lock.
    private void TellEnd(bool givenUp)
    {
        if (_begun)
        {
            FireToken();
        }
        else
        {
            LetGo();
        }

        if (givenUp)
        {
            // This is the thread of a timer or of whoever ended the bound.
            HandOver(default!, FailureOfGivenUp());
        }
    }

    // The token has fired when this returns: the next call of the caller may begin only then. That waits for a thread that has
    // started and not for what the provider does at its token.
    private void FireToken()
    {
        if (!_token.IsCancellationRequested)
        {
            _ = EndTokenAsync();
            SpinWait.SpinUntil(() => _token.IsCancellationRequested);
        }
    }

    // On a thread of its own, since the provider may block it, as Npgsql does until its cancel request is answered: the pool is
    // the application's too, and gives a new thread only after a while. What a callback throws reaches nobody, also not as an
    // exception that nobody observed.
    private async Task EndTokenAsync()
    {
        Task firing;
        try
        {
            firing = Task.Factory.StartNew(_token.Cancel, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (TaskSchedulerException)
        {
            // The system gives no thread, as in a process at its limit of them. The call has to end there too, so the pool runs
            // the callbacks, and the token has fired at once.
            firing = _token.CancelAsync();
        }

        await firing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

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
