using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Locks;

// Each name has one segment. Disposal may take its segment and then the
// uncertainty gate. No path holds two segments or takes them in reverse order.
// Of a child, attemptFailure says why it did not reach a master at its last attempt (Child.Following.FollowingLoop).
internal sealed class AdvisoryLocks(LatticeDatabaseOptions options, InstanceLifecycle lifecycle, TimeProvider time,
    Func<Exception?>? attemptFailure = null) : ILatticeLocks
{
    // On ARM64, 32 segments gave four independent names 4.99x the throughput of one gate
    // (median paired ratio) at 360 B per uncontended cycle. Collisions still compare full names ordinally.
    internal const int SegmentCount = 32;

    private readonly LockSegment[] _segments = options.Role == LatticeRoleEnum.Child ? [] : CreateSegments();
    private readonly Lock _uncertainGate = new();
    private volatile bool _hasUncertain;
    private readonly HashSet<Task> _uncertain = [];
    private volatile ChildLockConnection? _child;

    // Of a child: the connection its requests go to from now on; null once it has closed.
    public void Attach(ChildLockConnection? connection) => _child = connection;

    private static LockSegment[] CreateSegments()
    {
        var segments = new LockSegment[SegmentCount];
        for (var index = 0; index < segments.Length; index++)
        {
            segments[index] = new LockSegment();
        }

        return segments;
    }

    private LockSegment Segment(string name) =>
        _segments[StringComparer.Ordinal.GetHashCode(name) & (SegmentCount - 1)];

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

    internal ValueTask<ILatticeLockHandle?> Request(string name, LatticeLockModeEnum mode, TimeSpan timeout,
        CancellationToken token, MasterClaim? remote = null)
    {
        LockCodec.Validate(name, timeout);

        if (options.Role == LatticeRoleEnum.Child)
        {
            var child = _child;
            if (lifecycle.Read().RefusalIfNotReady() is { } refusal)
            {
                return ValueTask.FromException<ILatticeLockHandle?>(refusal);
            }

            // RequireAsync distinguishes a confirmed Busy from a missing reply. A cancelled token ranks before a master that
            // is away.
            return child is null || (child.HasEnded && !token.IsCancellationRequested)
                ? ValueTask.FromException<ILatticeLockHandle?>(new LatticeException(LatticeErrorEnum.Unavailable,
                    "This child has no connection to its master.", attemptFailure?.Invoke()))
                : child.AcquireAsync(name, mode, timeout, token);
        }

        var segment = Segment(name);
        lock (segment.Gate)
        {
            if (token.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<ILatticeLockHandle?>(token);
            }

            if (lifecycle.Read().RefusalIfNotReady() is { } refusal)
            {
                return ValueTask.FromException<ILatticeLockHandle?>(refusal);
            }

            if (!segment.Names.TryGetValue(name, out var queue))
            {
                queue = new LockQueue();
                segment.Names.Add(name, queue);
            }
            else
            {
                Advance(queue);
            }

            if (queue.Waiting.Count == 0 && queue.Compatible(mode))
            {
                return ValueTask.FromResult<ILatticeLockHandle?>(queue.Grant(this, name, mode, remote));
            }

            if (timeout == TimeSpan.Zero)
            {
                return default;
            }

            var waiter = new LockWaiter(this, name, mode, time, timeout, token, remote);
            queue.Waiting.AddLast(waiter.Node);
            waiter.Start();
            return new ValueTask<ILatticeLockHandle?>(waiter.Outcome.Task);
        }
    }

    // Notification can lag behind release, or arrive early on a coarse timer.
    public void Wake(LockWaiter waiter)
    {
        var segment = Segment(waiter.Name);
        lock (segment.Gate)
        {
            if (waiter.Node.List is null)
            {
                return;
            }

            if (Ended(waiter))
            {
                Advance(segment.Names[waiter.Name]);
            }
            else
            {
                waiter.Arm(waiter.Remaining);
            }
        }
    }

    private bool Ended(LockWaiter waiter)
    {
        // A cancellation observed only after the deadline cannot win merely
        // because its callback ran before the timer.
        var cancelled = waiter.Token.IsCancellationRequested;
        if (lifecycle.Read().HasEnded)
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
                waiter.Outcome.SetResult(queue.Grant(this, waiter.Name, waiter.Mode, waiter.Remote));
            }
        }
    }

    // A duplicate may stop waiting before the original reaches publication or
    // refusal. Only these exceptional joins need tracking, once per original.
    public void ObserveUncertain(Task original)
    {
        lock (_uncertainGate)
        {
            if (original.IsCompleted || lifecycle.Read().HasEnded || !_uncertain.Add(original))
            {
                return;
            }

            _hasUncertain = true;
        }

        _ = ForgetAsync(original);
    }

    private async Task ForgetAsync(Task original)
    {
        await original.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_uncertainGate)
        {
            _uncertain.Remove(original);
            LockBudget.Trim(_uncertain);
            _hasUncertain = _uncertain.Count != 0;
        }
    }

    private Task? EarlierWrites()
    {
        if (!_hasUncertain)
        {
            return null;
        }

        lock (_uncertainGate)
        {
            return Task.WhenAll(_uncertain);
        }
    }

    public ValueTask Release(LockHandle handle, bool remote = false)
    {
        var segment = Segment(handle.Name);
        lock (segment.Gate)
        {
            if (handle.Releasing is { } releasing)
            {
                return new ValueTask(releasing.Task);
            }

            if (!segment.Names.TryGetValue(handle.Name, out var queue) || !queue.Holders.Contains(handle))
            {
                return default;
            }

            // A remote holder has already waited for its own connection.
            var earlier = remote ? null : EarlierWrites();
            if (earlier is null || earlier.IsCompleted || lifecycle.Read().HasEnded)
            {
                Remove(segment, queue, handle);
                return default;
            }

            // Snapshot the earlier attempts. Traffic arriving later cannot
            // prolong this disposal, even if another caller also loses a reply.
            handle.Releasing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = ReleaseAfterSettlementAsync(segment, queue, handle, earlier);
            return new ValueTask(handle.Releasing.Task);
        }
    }

    private async Task ReleaseAfterSettlementAsync(LockSegment segment, LockQueue queue, LockHandle handle, Task settlement)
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

            await settlement.WaitAsync(PeerDeadline.TimerDelay(remaining), time)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await settlement.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (segment.Gate)
        {
            if (queue.Holders.Contains(handle))
            {
                Remove(segment, queue, handle);
            }

            handle.Releasing!.TrySetResult();
        }
    }

    private void Remove(LockSegment segment, LockQueue queue, LockHandle handle)
    {
        // Shutdown marks the lifecycle before the database notifies its holders.
        if (lifecycle.Read().HasEnded)
        {
            _ = handle.SignalLossAsync();
        }

        queue.Holders.Remove(handle);
        Advance(queue);
        if (queue.Holders.Count == 0)
        {
            segment.Names.Remove(handle.Name);
            LockBudget.Trim(segment.Names);
        }
        else
        {
            LockBudget.Trim(queue.Holders);
        }
    }

    public void Stop()
    {
        Interlocked.Exchange(ref _child, null)?.End();
        foreach (var segment in _segments)
        {
            Stop(segment);
        }

        lock (_uncertainGate)
        {
            _uncertain.Clear();
            LockBudget.Trim(_uncertain);
            _hasUncertain = false;
        }
    }

    private static void Stop(LockSegment segment)
    {
        lock (segment.Gate)
        {
            foreach (var queue in segment.Names.Values)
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

            segment.Names.Clear();
            LockBudget.Trim(segment.Names);
        }
    }

    private static LatticeException Unavailable() =>
        new(LatticeErrorEnum.Unavailable, "The master stopped before it could grant the advisory lock.");
}
