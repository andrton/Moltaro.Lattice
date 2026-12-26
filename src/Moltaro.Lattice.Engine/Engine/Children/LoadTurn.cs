using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Children;

// The place of one connection among the turns of its master (LoadTurns), from its Hello until it ends
// its capture or its connection, and its place in the line of memory until the connection ends. Dispose frees
// the turn, grants the head of the line and wakes the others. Its state is protected by the lock of its
// LoadTurns; its waits are taken outside it. An attempt to reserve runs under that lock and takes the lock of
// the budget inside it: the turns first, then the budget.
internal sealed class LoadTurn : IDisposable
{
    private readonly LoadTurns _turns;

    private StateEnum _state = StateEnum.Waiting;

    // While it waits: the start of its OpenTimeout, its join or the last freed turn, and the turns freed for
    // others that it has not reported yet. While it holds the turn: when the turn came, or null for a turn
    // granted at its join until its load first waits for memory; once the load has its memory, the start of
    // a later wait for memory, null until then.
    private long? _since;

    private int _freed;

    // Completed at the next change for a waiter: a grant, a freed turn, an expiry; for a turn in the line of
    // memory, a change of its lead.
    private TaskCompletionSource? _signal;

    internal LoadTurn(LoadTurns turns, long? since)
    {
        _turns = turns;
        _since = since;
    }

    // For a connection that has no turn (LoadTurns.WithoutTurn).
    internal LoadTurn(LoadTurns turns)
    {
        _turns = turns;
        _state = StateEnum.Left;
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

    // While it is in the line of memory: its rank there.
    internal MemoryRankEnum MemoryRank { get; set; }

    // While it is in the line of memory: whether its load is running and waits for more of its copy buffer.
    internal bool Running => MemoryRank == MemoryRankEnum.RunningLoad;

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

                // One reading of the clock decides the expiry and the time left, so that what is left is
                // never negative.
                var now = time.GetTimestamp();

                if (_state == StateEnum.Waiting && ExpiredAt(now))
                {
                    _turns.Leave(this);
                    Expire();
                }

                if (_state != StateEnum.Waiting)
                {
                    throw new TimeoutException($"No turn to load freed within the open timeout of {_turns.OpenTimeout}.");
                }

                left = _turns.OpenTimeout - time.GetElapsedTime(_since!.Value, now);
                signal = (_signal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            // The time passed or the state changed: the next round looks at which.
            await WaitAtMostAsync(signal, left, cancellationToken).ConfigureAwait(false);
        }
    }

    // For the holder of a turn: reserves the bytes of its load, and while the budget cannot hold them waits
    // for released memory, one load at a time, never by polling. TimeoutException once the master's
    // OpenTimeout has passed since the turn came, even when memory is released at that instant;
    // OperationCanceledException for the token.
    public Task ReserveAsync(long bytes, CancellationToken cancellationToken) =>
        ReserveAsync(bytes, MemoryRankEnum.Load, cancellationToken);

    // During its load: reserves the bytes of a larger copy buffer, and waits for them as ReserveAsync does,
    // ahead of the loads that wait for their first reservation, for an OpenTimeout from the start of this wait.
    public Task ReserveMoreAsync(long bytes, CancellationToken cancellationToken) =>
        ReserveAsync(bytes, MemoryRankEnum.RunningLoad, cancellationToken);

    // For a child that comes back: reserves the bytes of its connection as the piece of a request, and waits for them for an
    // OpenTimeout from the start of this wait.
    public Task ReserveResumeAsync(long bytes, CancellationToken cancellationToken) =>
        ReserveAsync(bytes, MemoryRankEnum.Piece, cancellationToken);

    // For the connection of a Ready child, whose turn has ended: reserves the bytes of a piece of a request that
    // the budget refused, in the line of memory behind the running loads and ahead of the loads that wait for
    // their first reservation, until the bound passes on the clock given, TimeoutException, or the token ends the
    // wait, OperationCanceledException. Both are checked before each attempt, so that memory freed at the instant
    // of the bound is not taken.
    public async Task ReservePieceAsync(long bytes, ForwardedDeadline bound, TimeProvider time, CancellationToken cancellationToken)
    {
        var beforeAttempt = _turns.BeforePieceReservation;
        var hooked = JoinMemoryLine(bytes, MemoryRankEnum.Piece, beforeAttempt);

        try
        {
            while (true)
            {
                BeforeAttempt(bytes, beforeAttempt, ref hooked);
                cancellationToken.ThrowIfCancellationRequested();

                if (bound.Left(time) <= TimeSpan.Zero)
                {
                    throw new TimeoutException("No memory for a piece of a forwarded request was freed within its bound.");
                }

                if (TryReserveInLine(bytes, ref hooked, out var wait))
                {
                    return;
                }

                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            LeaveMemoryLine();
        }
    }

    private async Task ReserveAsync(long bytes, MemoryRankEnum rank, CancellationToken cancellationToken)
    {
        var time = _turns.Time;
        var beforeAttempt = rank == MemoryRankEnum.Load ? _turns.BeforeReservation : null;
        var hooked = JoinMemoryLine(bytes, rank, beforeAttempt);

        try
        {
            while (true)
            {
                BeforeAttempt(bytes, beforeAttempt, ref hooked);

                if (TryReserveInLine(bytes, ref hooked, out var wait))
                {
                    break;
                }

                // Once granted, only the holder uses the start of its turn. A turn granted at its join starts
                // here, at its first wait, so that a load that waits for nothing reads no clock.
                _since ??= time.GetTimestamp();

                // Whatever ends the wait, the time is read before the next attempt, and a timer that fires
                // before the time is up is waited again.
                while (true)
                {
                    var left = _turns.OpenTimeout - time.GetElapsedTime(_since.Value);

                    if (left <= TimeSpan.Zero)
                    {
                        throw new TimeoutException($"No memory for a child was freed within the open timeout of {_turns.OpenTimeout}.");
                    }

                    if (wait.IsCompleted)
                    {
                        break;
                    }

                    await WaitAtMostAsync(wait, left, cancellationToken).ConfigureAwait(false);
                }
            }

            // A later wait of the load counts its OpenTimeout from its own start.
            _since = null;
        }
        finally
        {
            LeaveMemoryLine();
        }
    }

    // Joins the line of memory, once the hook has seen the bytes for the first attempt: true, as the hook ran.
    private bool JoinMemoryLine(long bytes, MemoryRankEnum rank, Action<long>? beforeAttempt)
    {
        beforeAttempt?.Invoke(bytes);

        lock (_turns.Gate)
        {
            _turns.JoinMemoryLine(this, rank);
        }

        return true;
    }

    // Before a round, outside the lock: when the turn leads the line of memory, the hook sees the bytes, once
    // for each round (hooked: it has seen them for the next one, as at the join).
    private void BeforeAttempt(long bytes, Action<long>? beforeAttempt, ref bool hooked)
    {
        if (hooked)
        {
            return;
        }

        lock (_turns.Gate)
        {
            hooked = _turns.LeadsMemoryLine(this);
        }

        if (hooked)
        {
            beforeAttempt?.Invoke(bytes);
        }
    }

    // One round in the line of memory: when the turn leads it, it tries to reserve the bytes, and true once they
    // are reserved. Otherwise wait completes at the next free counted for the bytes after the attempt, or when
    // the lead of the line changes, and the caller waits for it within its bound before the next round. The lead
    // is read and the attempt made under the lock of the turns, so that a waiter that joins ahead waits for the
    // attempt to end and its own ticket is not overwritten (MemoryBudget.BeginRetry).
    private bool TryReserveInLine(long bytes, ref bool hooked, out Task wait)
    {
        var budget = _turns.Budget;
        Task signal;
        long ticket;
        bool reserved;

        lock (_turns.Gate)
        {
            signal = (_signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

            // A hook that ran is used by this round, attempt or not, as at the join.
            if (!_turns.LeadsMemoryLine(this))
            {
                hooked = false;
                wait = signal;
                return false;
            }

            // The lead came after BeforeAttempt looked: the next round runs the hook first.
            if (!hooked)
            {
                wait = Task.CompletedTask;
                return false;
            }

            hooked = false;

            // The ticket counts the frees from before the attempt, so that a free between the attempt and the wait
            // is not missed (docs/design/storage-and-maintenance.md, "The wait of a child").
            ticket = budget.BeginRetry(bytes);

            try
            {
                reserved = budget.TryReserve(bytes);
            }
            finally
            {
                budget.EndRetry();
            }
        }

        // A waiter that joins ahead takes the lead and signals this one (LoadTurns.JoinMemoryLine).
        wait = reserved ? Task.CompletedTask : Task.WhenAny(budget.WhenFreedAfter(ticket), signal);
        return reserved;
    }

    private void LeaveMemoryLine()
    {
        lock (_turns.Gate)
        {
            _turns.LeaveMemoryLine(this);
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

    // Waits for the task until the time given has passed on the clock of delivery, whichever comes first;
    // the caller reads the clock to tell which, and waits again while time is left. The timer is armed for the time left
    // (PeerDeadline.TimerDelay): Task.WaitAsync would cut it to whole milliseconds. OperationCanceledException for the token.
    private async Task WaitAtMostAsync(Task wait, TimeSpan left, CancellationToken cancellationToken)
    {
        using var timeLeft = new CancellationTokenSource(PeerDeadline.TimerDelay(left), _turns.Time);
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeLeft.Token);

        try
        {
            await wait.WaitAsync(ends.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeLeft.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The time has passed.
        }
    }
}
