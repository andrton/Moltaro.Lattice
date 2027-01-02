using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Writes;

// The turn of the store: one holder at a time, the waiters served in the order they joined. A bounded waiter is refused
// once the bound has passed since each of its join, the last handover and the holder's last progress (Progress), each
// on the clock it was taken on. Each waiter is settled once, under _gate, which also protects the queue: a waiter refused
// is never handed the turn, and a waiter handed the turn is never refused. Its task completes after the lock, or before
// anyone has it.
internal sealed class StoreTurn
{
    private readonly Lock _gate = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private readonly TimeSpan _bound;
    private readonly Action? _waiting;
    private bool _held;
    private long _handedOver;

    public StoreTurn(TimeProvider time, TimeSpan bound, Action? waiting)
    {
        _bound = bound;
        _waiting = waiting;
        Progress = new AttemptProgress(time);
    }

    // What the holder's calls to the session have done: each report and each call that completed.
    public AttemptProgress Progress { get; }

    // For the tests of the engine (EngineDatabase.UnderWay).
    public bool IsHeld
    {
        get
        {
            lock (_gate)
            {
                return _held;
            }
        }
    }

    private TimeProvider Time => Progress.Time;

    // A wait bounded on the clock given fails with Unavailable once its bound passes (see the class); one with no clock
    // waits until the turn is had. The token ends any wait, and EndWaits one with endsWithWindow.
    public Task EnterAsync(TimeProvider? clock, CancellationToken cancellationToken, bool endsWithWindow = false)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        Waiter waiter;
        lock (_gate)
        {
            if (!_held)
            {
                _held = true;
                _handedOver = Time.GetTimestamp();
                return Task.CompletedTask;
            }

            waiter = new Waiter(this, clock, endsWithWindow);
            waiter.Node = _waiters.AddLast(waiter);
            try
            {
                waiter.Arm(cancellationToken);
            }
            catch
            {
                // Its caller does not wait, so the turn would be handed to nobody.
                Remove(waiter);
                throw;
            }
        }

        _waiting?.Invoke();
        return waiter.Entered.Task;
    }

    public void Leave()
    {
        Waiter? next;
        lock (_gate)
        {
            _handedOver = Time.GetTimestamp();
            next = _waiters.First?.Value;
            if (next is null)
            {
                // Nobody asks the store now, so it is not silent: the next call begins anew.
                Progress.SilentSince = null;
                _held = false;
                return;
            }

            Remove(next);
        }

        next.Cancelling.Dispose();
        next.Entered.TrySetResult();
    }

    // Refuses what waits for the turn on behalf of a write, each with a failure of its own.
    public void EndWaits(Func<Exception> failure)
    {
        List<Waiter> ended = [];
        lock (_gate)
        {
            var node = _waiters.First;
            while (node is not null)
            {
                var waiter = node.Value;
                node = node.Next;
                if (waiter.EndsWithWindow)
                {
                    Remove(waiter);
                    ended.Add(waiter);
                }
            }
        }

        foreach (var waiter in ended)
        {
            waiter.Cancelling.Dispose();
            waiter.Entered.TrySetException(failure());
        }
    }

    public static LatticeException TimedOut() => new(LatticeErrorEnum.Unavailable, "Waiting for the turn of the store timed out.");

    // Under the lock.
    private void Remove(Waiter waiter)
    {
        _waiters.Remove(waiter.Node!);
        waiter.Node = null;
        waiter.Timer?.Dispose();
    }

    private sealed class Waiter(StoreTurn turn, TimeProvider? clock, bool endsWithWindow)
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool EndsWithWindow => endsWithWindow;

        // Under the lock of the turn; Node is null once the waiter is settled.
        public long Joined;
        public LinkedListNode<Waiter>? Node;
        public ITimer? Timer;
        public CancellationTokenRegistration Cancelling;

        // Under the lock of the turn: arms what can end the wait before the turn is had. A token that has fired ends it here.
        public void Arm(CancellationToken cancellationToken)
        {
            if (clock is not null)
            {
                Joined = clock.GetTimestamp();
                using (ExecutionContext.SuppressFlow())
                {
                    Timer = clock.CreateTimer(static state => ((Waiter)state!).Expire(), this, PeerDeadline.TimerDelay(turn._bound),
                        Timeout.InfiniteTimeSpan);
                }
            }

            Cancelling = cancellationToken.UnsafeRegister(static (state, token) => ((Waiter)state!).Cancel(token), this);
        }

        public void Expire()
        {
            lock (turn._gate)
            {
                if (Node is null)
                {
                    return;
                }

                var holder = turn.Time.GetElapsedTime(Math.Max(turn._handedOver, turn.Progress.Last));
                var joined = clock!.GetElapsedTime(Joined);
                var left = turn._bound - (joined < holder ? joined : holder);
                if (left > TimeSpan.Zero)
                {
                    Timer!.Change(PeerDeadline.TimerDelay(left), Timeout.InfiniteTimeSpan);
                    return;
                }

                turn.Remove(this);
            }

            Cancelling.Dispose();
            Entered.TrySetException(TimedOut());
        }

        public void Cancel(CancellationToken token)
        {
            lock (turn._gate)
            {
                if (Node is null)
                {
                    return;
                }

                turn.Remove(this);
            }

            Entered.TrySetCanceled(token);
        }
    }
}
