using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Locks;

// What one connection of a child holds on this master: its advisory locks and its forwarded writes that are not settled.
// One gate serves both: the end refuses new writes, takes those registered and retires the locks in one step, and a
// lock goes on only once every write registered before its release, or before the end if it is still held then, is settled.
// So no write of the connection is published after the end has let its locks go on. Lock order: the writes lock, this
// gate, a name segment, never the reverse.
internal sealed class ConnectionHoldings(AdvisoryLocks locks, PositionClock clock, MemoryBudget budget)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ulong, MasterClaim> _claims = [];
    private ForwardedAttemptGroup? _firstGroup;
    private ForwardedAttemptGroup? _lastGroup;
    private ForwardedAttemptGroup? _idleGroup;
    private ulong _last;
    private Task? _ended;

    // For the tests of the engine: whether a forwarded write has not released its request.
    public bool HasRegistrations
    {
        get
        {
            lock (_gate)
            {
                return _firstGroup is not null;
            }
        }
    }

    // After End: completes once every write that registered has let go, which it does only after its reply is recorded, or
    // after the connection was reset for want of one (Writes.ForwardedOrigin).
    public Task Settlement => _ended!;

    public bool TryRegister(ForwardedOrigin origin)
    {
        lock (_gate)
        {
            if (_ended is not null)
            {
                return false;
            }

            if (_lastGroup is null)
            {
                _firstGroup = _idleGroup ?? new ForwardedAttemptGroup(_gate, Settled);
                _idleGroup = null;
                _lastGroup = _firstGroup;
            }
            else if (_lastGroup.Sealed)
            {
                var group = new ForwardedAttemptGroup(_gate, Settled);
                _lastGroup.Next = group;
                _lastGroup = group;
            }

            _lastGroup.Register();
            origin.Attempt = _lastGroup;
            return true;
        }
    }

    // Consecutive releases share one signal until another write arrives.
    // A group completed out of order cannot signal past an earlier write.
    private Task ThroughNow()
    {
        if (_lastGroup is null)
        {
            return Task.CompletedTask;
        }

        _lastGroup.Sealed = true;
        return _lastGroup.Settlement;
    }

    private void Settled(ForwardedAttemptGroup group, bool charged)
    {
        lock (_gate)
        {
            if (charged)
            {
                budget.Release(LockBudget.RegistrationBytes);
            }

            group.Pending--;
            while (_firstGroup is { Pending: 0 } ready)
            {
                _firstGroup = ready.Next;
                ready.Next = null;
                ready.Complete();

                // A fresh group per serial write cost 224 bytes. Keep one
                // unobserved group outside the chain of outstanding writes.
                if (ready.Reusable)
                {
                    _idleGroup = ready;
                }
            }

            if (_firstGroup is null)
            {
                _lastGroup = null;
            }
        }
    }

    public ValueTask<LockReply> AcceptAsync(LockRequest request) => AcceptAsync(request, out _);

    // Reserve both replies at admission so that a full budget cannot prevent
    // the sender confirming a release. The caller takes one credit at a time.
    public ValueTask<LockReply> AcceptAsync(LockRequest request, out bool credited)
    {
        credited = false;
        lock (_gate)
        {
            var id = request.Id;
            if (_ended is not null)
            {
                return ValueTask.FromResult(new LockReply(LockReplyKindEnum.Unavailable, id));
            }

            if (request.Kind == LockRequestKindEnum.Acquire)
            {
                if (id <= _last)
                {
                    throw Protocol.Invalid("Acquisition IDs must increase within a connection.");
                }

                _last = id;
                var bytes = LockBudget.ClaimBytes(request.Name!) + 2 * LockBudget.ReplyBytes;
                if (!budget.TryReserveWithinLimit(bytes))
                {
                    return ValueTask.FromResult(new LockReply(LockReplyKindEnum.Unavailable, id));
                }

                var claim = new MasterClaim(locks, clock, request) { Charged = bytes - LockBudget.ReplyBytes };
                credited = true;
                _claims.Add(id, claim);
                return ReplyAsync(id, claim);
            }

            if (!_claims.TryGetValue(id, out var existing))
            {
                return ValueTask.FromResult(new LockReply(LockReplyKindEnum.Retired, id));
            }

            if (existing.Retirement is null)
            {
                existing.Charged -= LockBudget.ReplyBytes;
                credited = true;
            }

            return new ValueTask<LockReply>(RetireAsync(id, existing));
        }
    }

    private void Remove(ulong id)
    {
        if (_claims.Remove(id, out var claim))
        {
            LockBudget.Trim(_claims);
            budget.Release(claim.Charged);
        }
    }

    private async ValueTask<LockReply> ReplyAsync(ulong id, MasterClaim claim)
    {
        await ((Task)claim.Outcome).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Task<LockReply> retirement;
        lock (_gate)
        {
            if (_ended is not null)
            {
                return new LockReply(LockReplyKindEnum.Unavailable, id);
            }

            if (claim.Retirement is null)
            {
                if (claim.Outcome.IsCompletedSuccessfully && claim.Outcome.Result is { } held &&
                    !held.LockLostToken.IsCancellationRequested)
                {
                    return new LockReply(LockReplyKindEnum.Granted, id, claim.Position);
                }

                Remove(id);
                var busy = claim.Outcome.IsCompletedSuccessfully && claim.Outcome.Result is null;
                return new LockReply(busy ? LockReplyKindEnum.Busy : LockReplyKindEnum.Unavailable, id);
            }

            retirement = claim.Retirement;
        }

        return await retirement.ConfigureAwait(false);
    }

    private Task<LockReply> RetireAsync(ulong id, MasterClaim claim)
    {
        if (claim.Retirement is null)
        {
            // Only the engine's queue waiter receives this cancellation.
            claim.Cancellation.Cancel();
            // A cancelled waiter need not subscribe to every outstanding write.
            // If a grant can still win, snapshot here before later registrations.
            var outcome = claim.Outcome;
            var noGrant = outcome.IsCompleted && (!outcome.IsCompletedSuccessfully || outcome.Result is null);
            var earlier = noGrant ? Task.CompletedTask : _ended ?? ThroughNow();
            claim.Retirement = FinishAsync(id, claim, earlier);
        }

        return claim.Retirement;
    }

    private async Task<LockReply> FinishAsync(ulong id, MasterClaim claim, Task earlier)
    {
        await ((Task)claim.Outcome).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (claim.Outcome.IsCompletedSuccessfully && claim.Outcome.Result is LockHandle held)
        {
            await earlier.ConfigureAwait(false);
            while (true)
            {
                Task remaining;
                lock (_gate)
                {
                    // End can cover later writes if this grant is still held.
                    if (_ended is null || _ended.IsCompleted)
                    {
                        _ = locks.Release(held, remote: true);
                        Remove(id);
                        break;
                    }

                    remaining = _ended;
                }

                await remaining.ConfigureAwait(false);
            }
        }
        else
        {
            lock (_gate)
            {
                Remove(id);
            }
        }

        return new LockReply(LockReplyKindEnum.Retired, id);
    }

    public void End()
    {
        lock (_gate)
        {
            if (_ended is not null)
            {
                return;
            }

            _ended = ThroughNow();
            foreach (var (id, claim) in _claims.ToArray())
            {
                _ = RetireAsync(id, claim);
            }
        }
    }
}
