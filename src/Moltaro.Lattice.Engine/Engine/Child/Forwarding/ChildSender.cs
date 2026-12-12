using Moltaro.Lattice.Engine.Lifecycle;

namespace Moltaro.Lattice.Engine.Child.Forwarding;

// Sends the writes of one child to its master in FIFO order. Before each request
// frame or when idle, it sends the newest Applied the follower has published.
// A send uses the connection's charged buffer. Forwarder holds each request's
// charge until the reply or an earlier failure.
//
// The lock protects membership, both links on each queued call and shutdown.
// Admission, withdrawal and take each decide under it. A call leaves the queue
// before it can complete and return its charge. No lock spans a send or wait.
//
// Once taken, a write waits for its real outcome. Only the sender owns the
// current send. If it fails before the last frame is accepted, the master
// cannot execute it. A successful send leaves the reply to PendingRequests.
// Either end of the connection stops the other. See "A write through a child"
// in docs/design/milestone-1-engine-contract.md and exception X6.
internal sealed class ChildSender
{
    private readonly MasterLink _link;

    private readonly PendingRequests _pending;

    private readonly Lock _lock = new();

    private readonly InstanceLifecycle _lifecycle;

    private ForwardedCall? _first;
    private ForwardedCall? _last;

    private bool _ended;

    // Completed by the next wake; the sender makes it before it looks for work, so that a wake after the
    // look completes the signal it waits on.
    private TaskCompletionSource? _signal;

    // The newest sequence the follower has applied, and whether it has published one; the last one sent.
    private long _applied = -1;

    private long _sentApplied = -1;

    // The correlation id of the last request taken.
    private ulong _lastId;

    public ChildSender(MasterLink link, PendingRequests pending, InstanceLifecycle lifecycle)
    {
        _link = link;
        _pending = pending;
        _lifecycle = lifecycle;
    }

    // Tests inspect actual queue membership while a send is held.
    internal int QueuedCount
    {
        get
        {
            lock (_lock)
            {
                var count = 0;
                for (var call = _first; call is not null; call = call.Next)
                {
                    count++;
                }

                return count;
            }
        }
    }

    // Register before admission, outside the lock. A cancellation that ran too
    // early to find a link is visible on the token when we decide whether to admit.
    public bool TryQueue(ForwardedCall call, CancellationToken cancellationToken)
    {
        call.WithdrawOn(cancellationToken);
        lock (_lock)
        {
            var state = _lifecycle.Read();
            if (_ended || state.IsLost || state.RefusesReads || cancellationToken.IsCancellationRequested)
            {
                call.Unregister();
                return false;
            }

            call.Previous = _last;
            if (_last is null)
            {
                _first = call;
            }
            else
            {
                _last.Next = call;
            }

            _last = call;
        }

        Wake();
        return true;
    }

    // Only the head can be queued without a predecessor. The callback may run
    // before admission or after another thread has removed the call.
    public void Withdraw(ForwardedCall call)
    {
        lock (_lock)
        {
            if (call.Previous is not null || _first == call)
            {
                Remove(call);
            }
        }
    }

    // For the follower: everything up to the sequence is applied; the sender tells the master.
    public void Acknowledge(ulong applied)
    {
        Volatile.Write(ref _applied, (long)applied);
        Wake();
    }

    // Sends until the connection ends (see the class). It never fails: the end of the connection is the
    // whole of what a failure does, and the token ends it. Ending is cancelled when the sender ends, so
    // that the following ends with it.
    public async Task RunAsync(CancellationTokenSource ending, CancellationToken cancellationToken)
    {
        ForwardedCall? sending = null;

        try
        {
            while (true)
            {
                var signal = Signal();

                if (TakeNext() is { } call)
                {
                    sending = call;
                    await SendAsync(call, cancellationToken).ConfigureAwait(false);
                    sending = null;

                    continue;
                }

                if (AddApplied())
                {
                    await _link.SendAsync(cancellationToken).ConfigureAwait(false);

                    continue;
                }

                await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The connection ended, whatever ended it (see the class).
        }
        finally
        {
            await ending.CancelAsync().ConfigureAwait(false);

            if (sending is not null)
            {
                _pending.TryRemove(sending);
                sending.Fail(ForwardedCall.NotExecuted());
            }

            lock (_lock)
            {
                _ended = true;
            }

            // After shutdown every remaining call ends as it leaves the queue.
            TakeNext();
        }
    }

    // Sends the request of the call a frame at a time, each after the newest applied sequence (see the
    // class).
    private async Task SendAsync(ForwardedCall call, CancellationToken cancellationToken)
    {
        call.CorrelationId = ++_lastId;

        if (!_pending.TryRegister(call))
        {
            throw new OperationCanceledException("The connection to the master has ended.");
        }

        var request = call.Request;

        for (var index = 0; index < request.FrameCount; index++)
        {
            AddApplied();
            _link.AddRequest(call.CorrelationId, last: index == request.FrameCount - 1, request.Frame(index));
            await _link.SendAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Release the lock between calls so a long run of cancellations cannot
    // exclude another caller or a withdrawal for the entire drain.
    private ForwardedCall? TakeNext()
    {
        while (true)
        {
            lock (_lock)
            {
                var call = _first;
                if (call is null || Remove(call))
                {
                    return call;
                }
            }
        }
    }

    // Under the lock. Only a live call removed by the sender can proceed to a send.
    private bool Remove(ForwardedCall call)
    {
        if (call.Previous is { } previous)
        {
            previous.Next = call.Next;
        }
        else
        {
            _first = call.Next;
        }

        if (call.Next is { } next)
        {
            next.Previous = call.Previous;
        }
        else
        {
            _last = call.Previous;
        }

        call.Previous = null;
        call.Next = null;
        call.Unregister();
        return !call.EndIfStopped(_lifecycle, _ended);
    }

    // Adds an Applied of the newest applied sequence when it was not sent yet; false when there is none to
    // send.
    private bool AddApplied()
    {
        var applied = Volatile.Read(ref _applied);

        if (applied < 0 || applied == _sentApplied)
        {
            return false;
        }

        _link.AddApplied((ulong)applied);
        _sentApplied = applied;

        return true;
    }

    private TaskCompletionSource Signal()
    {
        var signal = Volatile.Read(ref _signal);

        if (signal is null)
        {
            var made = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            signal = Interlocked.CompareExchange(ref _signal, made, null) ?? made;
        }

        return signal;
    }

    private void Wake() => Interlocked.Exchange(ref _signal, null)?.TrySetResult();
}
