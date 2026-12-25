using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Locks;

// One ordered outbox and one set of owners for the lifetime of a link.
// The gate orders delivery, cancellation and end. Waiting for the position
// and notifying the transport both happen outside it. Under it a reservation
// may take the lock of the child's TransactionAssembler, then the budget's.
internal sealed class ChildLockConnection(LatticeDatabaseOptions options, PositionClock clock, TimeProvider time,
    Action notifySender, Action retire, MemoryBudget budget)
{
    private readonly Lock _gate = new();
    private readonly Queue<LockRequest> _outgoing = [];
    private readonly Dictionary<ulong, LockExchange> _waiting = [];
    private readonly Dictionary<ulong, ChildLockHandle> _held = [];
    private readonly Dictionary<ulong, long> _charges = [];
    private readonly CancellationTokenSource _disconnected = new();
    private ulong _last;
    private long _enqueued;
    private long _taken;
    private volatile bool _ended;

    public long Enqueued => Volatile.Read(ref _enqueued);

    public CancellationToken Disconnected => _disconnected.Token;

    public ValueTask<ILatticeLockHandle?> AcquireAsync(string name, LatticeLockModeEnum mode,
        TimeSpan timeout, bool tryOnly, CancellationToken cancellationToken = default)
    {
        LockCodec.Validate(name, timeout);
        return AcquireValidatedAsync(name, mode, timeout, tryOnly, cancellationToken);
    }

    internal ValueTask<ILatticeLockHandle?> AcquireValidatedAsync(string name, LatticeLockModeEnum mode,
        TimeSpan timeout, bool tryOnly, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<ILatticeLockHandle?>(cancellationToken);
        }

        LockExchange exchange;
        lock (_gate)
        {
            if (_ended || _last == ulong.MaxValue)
            {
                return ValueTask.FromException<ILatticeLockHandle?>(Unavailable());
            }

            var bytes = LockBudget.ClaimBytes(name);
            if (!budget.TryReserveTakingIdle(bytes, lendsReserve: false))
            {
                return ValueTask.FromException<ILatticeLockHandle?>(new LatticeException(LatticeErrorEnum.Unavailable,
                    "The child cannot hold this advisory lock request within its memory limit.")
                {
                    Limit = LatticeLimitEnum.Memory
                });
            }

            _charges.Add(_last + 1, bytes);

            exchange = Enqueue(new LockRequest(LockRequestKindEnum.Acquire, ++_last, name, mode, timeout));
        }

        Notify();
        return DeliverAsync(exchange, name, mode, tryOnly, cancellationToken);
    }

    private async ValueTask<ILatticeLockHandle?> DeliverAsync(LockExchange exchange, string name, LatticeLockModeEnum mode,
        bool tryOnly, CancellationToken cancellationToken)
    {
        var cleanup = true;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disconnected.Token);
            var reply = await WaitAsync(exchange, linked.Token).ConfigureAwait(false);
            if (reply is { Kind: LockReplyKindEnum.Busy or LockReplyKindEnum.Unavailable })
            {
                cleanup = false;
                cancellationToken.ThrowIfCancellationRequested();
                if (reply.Value.Kind == LockReplyKindEnum.Unavailable)
                {
                    throw Unavailable();
                }

                return tryOnly ? null : throw new LatticeException(
                    LatticeErrorEnum.LockAcquisitionTimeout, "The advisory lock was still busy when its wait expired.");
            }

            if (reply is not { Kind: LockReplyKindEnum.Granted } grant)
            {
                throw Unavailable();
            }

            cancellationToken.ThrowIfCancellationRequested();
            await clock.WaitAsync(grant.Position, options.SynchronizationTimeout, linked.Token).ConfigureAwait(false);

            lock (_gate)
            {
                if (_ended)
                {
                    throw Unavailable();
                }

                cancellationToken.ThrowIfCancellationRequested();
                var handle = new ChildLockHandle(this, exchange.Id, name, mode);
                _held.Add(exchange.Id, handle);
                cleanup = false;
                return handle;
            }
        }
        catch (LatticeException error) when (error.Error == LatticeErrorEnum.SynchronizationTimeout && _ended)
        {
            // The position clock can observe a lost master before the linked
            // cancellation reaches this waiter.
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable();
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unavailable();
        }
        finally
        {
            if (cleanup)
            {
                await CleanupAsync(new LockRequest(LockRequestKindEnum.Cancel, exchange.Id)).ConfigureAwait(false);
            }
        }
    }

    public Task ReleaseAsync(ulong id) => CleanupAsync(new LockRequest(LockRequestKindEnum.Release, id));

    private async Task CleanupAsync(LockRequest request)
    {
        LockExchange exchange;
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            exchange = Enqueue(request);
        }

        Notify();
        try
        {
            if (await WaitAsync(exchange, _disconnected.Token).ConfigureAwait(false) is null)
            {
                End(notifyTransport: true);
            }
        }
        catch (OperationCanceledException) when (_disconnected.IsCancellationRequested)
        {
            // End has already invalidated every handle.
        }
    }

    private LockExchange Enqueue(LockRequest request)
    {
        var exchange = new LockExchange(request, time, options.SlowPeerTimeout);
        _waiting.Add(request.Id, exchange);
        _outgoing.Enqueue(request);
        Volatile.Write(ref _enqueued, _enqueued + 1);
        return exchange;
    }

    public bool TryDequeue(out LockRequest request, long beforeWrite = long.MaxValue)
    {
        lock (_gate)
        {
            if (_taken == beforeWrite || !_outgoing.TryDequeue(out request))
            {
                request = default;
                return false;
            }

            _taken++;
            LockBudget.Trim(_outgoing);
            return true;
        }
    }

    public void Receive(LockReply reply)
    {
        LockExchange? exchange;
        ChildLockHandle? released = null;
        lock (_gate)
        {
            if (!_waiting.TryGetValue(reply.Id, out exchange) || !exchange.Receive(reply))
            {
                return;
            }

            if (exchange.Reply is { Kind: LockReplyKindEnum.Retired })
            {
                // Disposal can complete before the cleanup task resumes.
                // Return its queue position before publishing that completion.
                RemoveWaiting(reply.Id);
                _held.Remove(reply.Id, out released);
                LockBudget.Trim(_held);
            }

            if (exchange.Reply is { Kind: not LockReplyKindEnum.Granted } && _charges.Remove(reply.Id, out var bytes))
            {
                LockBudget.Trim(_charges);
                budget.Release(bytes);
            }
        }

        released?.Released();
        exchange.Signal.TrySetResult();
    }

    private async Task<LockReply?> WaitAsync(LockExchange exchange, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                TimeSpan remaining;
                lock (_gate)
                {
                    remaining = exchange.Remaining;
                    if (exchange.Reply.HasValue || _ended || remaining <= TimeSpan.Zero)
                    {
                        return exchange.Reply;
                    }
                }

                try
                {
                    await exchange.Signal.Task.WaitAsync(PeerDeadline.TimerDelay(remaining), time, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // A coarse timer may fire early or race a reply recorded in time.
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                RemoveWaiting(exchange.Id);
            }
        }
    }

    private void RemoveWaiting(ulong id)
    {
        if (_waiting.Remove(id))
        {
            LockBudget.Trim(_waiting);
        }
    }

    // A stalled notification must not prevent a deadline from being armed.
    private void Notify() =>
        ThreadPool.UnsafeQueueUserWorkItem(static owner => owner.NotifySender(), this, preferLocal: false);

    private void NotifySender()
    {
        try
        {
            notifySender();
        }
        catch (Exception)
        {
            End(notifyTransport: true);
        }
    }

    public void End() => End(notifyTransport: false);

    private void End(bool notifyTransport)
    {
        ChildLockHandle[] handles;
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            handles = [.. _held.Values];
            // CancelAsync marks each token synchronously but dispatches callbacks
            // elsewhere. A concurrent End must see all marks before it returns.
            foreach (var handle in handles)
            {
                handle.MarkLost();
            }

            _held.Clear();
            _waiting.Clear();
            _outgoing.Clear();
            foreach (var bytes in _charges.Values)
            {
                budget.Release(bytes);
            }

            _charges.Clear();
            _held.TrimExcess();
            _waiting.TrimExcess();
            _outgoing.TrimExcess();
            _charges.TrimExcess();
        }

        foreach (var handle in handles)
        {
            handle.Released();
        }

        _ = _disconnected.CancelAsync();
        if (notifyTransport)
        {
            _ = NotifyRetirementAsync();
        }
    }

    // Transport teardown cannot extend cleanup or replace the caller's error.
    private async Task NotifyRetirementAsync() =>
        await Task.Run(retire).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private static LatticeException Unavailable() =>
        new(LatticeErrorEnum.Unavailable, "The advisory lock could not be confirmed on this connection.");
}
