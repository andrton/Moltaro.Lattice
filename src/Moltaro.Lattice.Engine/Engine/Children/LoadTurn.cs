namespace Moltaro.Lattice.Engine.Children;

// The place of one connection among the turns of its master (LoadTurns), from its Hello until it ends
// its capture or its connection. Dispose frees the turn, grants the head of the line and wakes the others.
// Its state is protected by the lock of its LoadTurns; its waits are taken outside it.
internal sealed class LoadTurn : IDisposable
{
    private readonly LoadTurns _turns;

    private StateEnum _state = StateEnum.Waiting;

    // While it waits: the start of its OpenTimeout, its join or the last freed turn, and the turns freed for
    // others that it has not reported yet. While it holds the turn: when the turn came, or null for a turn
    // granted at its join until its load first waits for memory.
    private long? _since;

    private int _freed;

    // Completed at the next change for a waiter: a grant, a freed turn, an expiry; for the holder of a turn
    // that waits for memory, its lead of the line of memory.
    private TaskCompletionSource? _signal;

    internal LoadTurn(LoadTurns turns, long? since)
    {
        _turns = turns;
        _since = since;
    }

    private enum StateEnum
    {
        Waiting,
        Granted,
        Expired,
        Left,
    }

    // Its node in the line, while it waits for a turn, and in the line of memory, while it waits for memory.
    internal LinkedListNode<LoadTurn>? Place { get; set; }

    internal LinkedListNode<LoadTurn>? MemoryPlace { get; set; }

    // True when the turn is granted, false when a turn freed for another connection and this one still
    // waits. TimeoutException at the master's OpenTimeout, counted from the later of the join and the last
    // freed turn; OperationCanceledException for the token.
    public async Task<bool> WaitAsync(CancellationToken cancellationToken)
    {
        var time = _turns.Time;

        while (true)
        {
            Task signal;
            TimeSpan left;

            lock (_turns.Gate)
            {
                if (_state == StateEnum.Granted)
                {
                    return true;
                }

                if (_freed > 0)
                {
                    _freed--;

                    return false;
                }

                if (_state == StateEnum.Waiting && ExpiredAt(time.GetTimestamp()))
                {
                    _turns.Leave(this);
                    Expire();
                }

                if (_state != StateEnum.Waiting)
                {
                    throw new TimeoutException($"No turn to load freed within the open timeout of {_turns.OpenTimeout}.");
                }

                left = _turns.OpenTimeout - time.GetElapsedTime(_since!.Value);
                signal = (_signal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            // The time passed or the state changed: the next round looks at which.
            await WaitOrTimeAsync(signal, left, cancellationToken).ConfigureAwait(false);
        }
    }

    // For the holder of a turn: reserves the bytes of its load, and while the budget cannot hold them waits
    // for released memory, one load at a time, oldest first, never by polling. TimeoutException at the
    // master's OpenTimeout; OperationCanceledException for the token.
    public async Task ReserveAsync(long bytes, CancellationToken cancellationToken)
    {
        var budget = _turns.Budget;
        var time = _turns.Time;
        var hooked = true;

        _turns.BeforeReservation?.Invoke(bytes);

        lock (_turns.Gate)
        {
            _turns.JoinMemoryLine(this);
        }

        try
        {
            while (true)
            {
                Task wait;
                bool leads;

                lock (_turns.Gate)
                {
                    leads = _turns.LeadsMemoryLine(this);
                    wait = leads ? Task.CompletedTask : (_signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }

                if (leads)
                {
                    if (!hooked)
                    {
                        _turns.BeforeReservation?.Invoke(bytes);
                    }

                    // The ticket counts the frees from before the attempt, so that a free between the attempt
                    // and the wait is not missed (Storage.Budgeting.MemoryBudget, "The wait").
                    var ticket = budget.BeginRetry();
                    bool reserved;

                    try
                    {
                        reserved = budget.TryReserve(bytes);
                    }
                    finally
                    {
                        budget.EndRetry();
                    }

                    if (reserved)
                    {
                        return;
                    }

                    wait = budget.WhenFreedAfter(ticket);
                }

                hooked = false;

                // Once granted, only the holder uses the start of its turn. A turn granted at its join starts
                // here, at its first wait, so that a load that waits for nothing reads no clock.
                _since ??= time.GetTimestamp();
                var left = _turns.OpenTimeout - time.GetElapsedTime(_since.Value);

                if (left <= TimeSpan.Zero || !await WaitOrTimeAsync(wait, left, cancellationToken).ConfigureAwait(false))
                {
                    throw new TimeoutException($"No memory for a load was freed within the open timeout of {_turns.OpenTimeout}.");
                }
            }
        }
        finally
        {
            lock (_turns.Gate)
            {
                _turns.LeaveMemoryLine(this);
            }
        }
    }

    public void Dispose()
    {
        lock (_turns.Gate)
        {
            switch (_state)
            {
                case StateEnum.Waiting:
                    _turns.Leave(this);
                    break;

                case StateEnum.Granted:
                    _state = StateEnum.Left;
                    _turns.Free();
                    break;
            }

            _state = StateEnum.Left;
        }
    }

    // Under the lock of the turns: whether the OpenTimeout of the waiter has passed at the instant given.
    internal bool ExpiredAt(long now) => _turns.Time.GetElapsedTime(_since!.Value, now) >= _turns.OpenTimeout;

    // Under the lock of the turns, for a waiter that left the line: it is granted the turn now.
    internal void Grant(long? now)
    {
        _state = StateEnum.Granted;
        _since = now;
        Signal();
    }

    // Under the lock of the turns, for a waiter that left the line: its OpenTimeout has passed.
    internal void Expire()
    {
        _state = StateEnum.Expired;
        Signal();
    }

    // Under the lock of the turns, for a waiter still in the line: a turn freed for another.
    internal void Wake(long now)
    {
        _since = now;
        _freed++;
        Signal();
    }

    // Under the lock of the turns: completes the wait in progress; its continuation runs outside the lock.
    internal void Signal()
    {
        _signal?.TrySetResult();
        _signal = null;
    }

    // Waits for the task at most the time given on the clock of delivery; false when the time passed.
    private async Task<bool> WaitOrTimeAsync(Task wait, TimeSpan left, CancellationToken cancellationToken)
    {
        try
        {
            await wait.WaitAsync(left, _turns.Time, cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
