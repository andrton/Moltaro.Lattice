using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Engine.Lifecycle;

namespace Moltaro.Lattice.Engine.Locks;

// The master arbitrates all names under one private gate. The lifecycle is read
// without taking any other engine lock. No completion runs user code under the gate.
internal sealed class AdvisoryLocks(LatticeDatabaseOptions options, InstanceLifecycle lifecycle, TimeProvider time) : ILatticeLocks
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LockQueue> _names = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _uncertain = [];

    public ValueTask<ILatticeLockHandle> AcquireSharedAsync(
        string name, CancellationToken cancellationToken = default) =>
        RequireAsync(Request(name, LatticeLockModeEnum.Shared, options.LockAcquisitionTimeout, cancellationToken));

    public ValueTask<ILatticeLockHandle> AcquireSharedAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RequireAsync(Request(name, LatticeLockModeEnum.Shared, timeout, cancellationToken));

    public ValueTask<ILatticeLockHandle> AcquireExclusiveAsync(
        string name, CancellationToken cancellationToken = default) =>
        RequireAsync(Request(name, LatticeLockModeEnum.Exclusive, options.LockAcquisitionTimeout, cancellationToken));

    public ValueTask<ILatticeLockHandle> AcquireExclusiveAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RequireAsync(Request(name, LatticeLockModeEnum.Exclusive, timeout, cancellationToken));

    public ValueTask<ILatticeLockHandle?> TryAcquireSharedAsync(
        string name, CancellationToken cancellationToken = default) =>
        Request(name, LatticeLockModeEnum.Shared, TimeSpan.Zero, cancellationToken);

    public ValueTask<ILatticeLockHandle?> TryAcquireSharedAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        Request(name, LatticeLockModeEnum.Shared, timeout, cancellationToken);

    public ValueTask<ILatticeLockHandle?> TryAcquireExclusiveAsync(
        string name, CancellationToken cancellationToken = default) =>
        Request(name, LatticeLockModeEnum.Exclusive, TimeSpan.Zero, cancellationToken);

    public ValueTask<ILatticeLockHandle?> TryAcquireExclusiveAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        Request(name, LatticeLockModeEnum.Exclusive, timeout, cancellationToken);

    private static async ValueTask<ILatticeLockHandle> RequireAsync(ValueTask<ILatticeLockHandle?> request) =>
        await request.ConfigureAwait(false) ?? throw new LatticeException(
            LatticeErrorEnum.LockAcquisitionTimeout, "The advisory lock was still busy when its wait expired.");

    private ValueTask<ILatticeLockHandle?> Request(string name, LatticeLockModeEnum mode, TimeSpan timeout, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!WellFormedText.IsWellFormed(name))
        {
            throw new ArgumentException("The lock name must be well-formed Unicode.", nameof(name));
        }

        if (timeout != TimeSpan.Zero && !LatticeDatabaseOptions.IsFiniteTimeout(timeout))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The contention timeout must be between zero and one day.");
        }

        if (options.Role == LatticeRoleEnum.Child)
        {
            throw new NotSupportedException("Advisory locks on a child are not implemented yet.");
        }

        lock (_gate)
        {
            if (token.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<ILatticeLockHandle?>(token);
            }

            if (lifecycle.Read().RefusalIfNotReady() is { } refusal)
            {
                return ValueTask.FromException<ILatticeLockHandle?>(refusal);
            }

            if (!_names.TryGetValue(name, out var queue))
            {
                queue = new LockQueue();
                _names.Add(name, queue);
            }
            else
            {
                Advance(queue);
            }

            if (queue.Waiting.Count == 0 && queue.Compatible(mode))
            {
                return ValueTask.FromResult<ILatticeLockHandle?>(queue.Grant(this, name, mode));
            }

            if (timeout == TimeSpan.Zero)
            {
                return default;
            }

            var waiter = new LockWaiter(this, name, mode, time, timeout, token);
            queue.Waiting.AddLast(waiter.Node);
            waiter.Start();
            return new ValueTask<ILatticeLockHandle?>(waiter.Outcome.Task);
        }
    }

    // Notification can lag behind release, or arrive early on a coarse timer.
    public void Wake(LockWaiter waiter)
    {
        lock (_gate)
        {
            if (waiter.Node.List is null)
            {
                return;
            }

            if (Ended(waiter))
            {
                Advance(_names[waiter.Name]);
            }
            else
            {
                waiter.Arm(waiter.Remaining);
            }
        }
    }

    private static TimeSpan TimerDelay(TimeSpan remaining) =>
        TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds));

    private bool Ended(LockWaiter waiter)
    {
        // A cancellation observed only after the deadline cannot win merely
        // because its callback ran before the timer.
        var cancelled = waiter.Token.IsCancellationRequested;
        if (lifecycle.Read().RefusesReads)
        {
            waiter.Remove();
            waiter.Outcome.SetException(Unavailable());
        }
        else if (waiter.Remaining <= TimeSpan.Zero)
        {
            waiter.Remove();
            waiter.Outcome.SetResult(null);
        }
        else if (cancelled)
        {
            waiter.Remove();
            waiter.Outcome.SetCanceled(waiter.Token);
        }
        else
        {
            return false;
        }

        return true;
    }

    private void Advance(LockQueue queue)
    {
        while (queue.Waiting.First is { Value: var waiter })
        {
            if (!Ended(waiter))
            {
                if (!queue.Compatible(waiter.Mode))
                {
                    return;
                }

                waiter.Remove();
                waiter.Outcome.SetResult(queue.Grant(this, waiter.Name, waiter.Mode));
            }
        }
    }

    // A duplicate may stop waiting before the original reaches publication or
    // refusal. Only these exceptional joins need tracking, once per original.
    public void ObserveUncertain(Task original)
    {
        lock (_gate)
        {
            if (original.IsCompleted || lifecycle.Read().RefusesReads || !_uncertain.Add(original))
            {
                return;
            }
        }

        _ = ForgetAsync(original);
    }

    private async Task ForgetAsync(Task original)
    {
        await original.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_gate)
        {
            _uncertain.Remove(original);
        }
    }

    public ValueTask Release(LockHandle handle)
    {
        lock (_gate)
        {
            if (handle.Releasing is { } releasing)
            {
                return new ValueTask(releasing.Task);
            }

            if (!_names.TryGetValue(handle.Name, out var queue) || !queue.Holders.Contains(handle))
            {
                return default;
            }

            if (_uncertain.Count == 0 || lifecycle.Read().RefusesReads)
            {
                Remove(queue, handle);
                return default;
            }

            // Snapshot the earlier attempts. Traffic arriving later cannot
            // prolong this disposal, even if another caller also loses a reply.
            handle.Releasing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = ReleaseAfterSettlementAsync(queue, handle, Task.WhenAll(_uncertain));
            return new ValueTask(handle.Releasing.Task);
        }
    }

    private async Task ReleaseAfterSettlementAsync(LockQueue queue, LockHandle handle, Task settlement)
    {
        var started = time.GetTimestamp();
        while (true)
        {
            var remaining = options.SlowPeerTimeout - time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                _ = handle.SignalLossAsync();
                handle.Releasing!.TrySetResult();
                break;
            }

            if (settlement.IsCompleted)
            {
                break;
            }

            await settlement.WaitAsync(TimerDelay(remaining), time)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await settlement.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_gate)
        {
            if (queue.Holders.Contains(handle))
            {
                Remove(queue, handle);
            }

            handle.Releasing!.TrySetResult();
        }
    }

    private void Remove(LockQueue queue, LockHandle handle)
    {
        // Shutdown marks the lifecycle before the database notifies its holders.
        if (lifecycle.Read().RefusesReads)
        {
            _ = handle.SignalLossAsync();
        }

        queue.Holders.Remove(handle);
        Advance(queue);
        if (queue.Holders.Count == 0)
        {
            _names.Remove(handle.Name);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            foreach (var queue in _names.Values)
            {
                while (queue.Waiting.First is { Value: var waiter })
                {
                    waiter.Remove();
                    waiter.Outcome.SetException(Unavailable());
                }

                foreach (var handle in queue.Holders)
                {
                    _ = handle.SignalLossAsync();
                    handle.Releasing?.TrySetResult();
                }

                queue.Holders.Clear();
            }

            _names.Clear();
            _uncertain.Clear();
        }
    }

    private static LatticeException Unavailable() =>
        new(LatticeErrorEnum.Unavailable, "The master stopped before it could grant the advisory lock.");
}
