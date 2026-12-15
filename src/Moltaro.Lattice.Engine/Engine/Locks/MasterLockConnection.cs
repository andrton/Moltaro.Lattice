using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;

namespace Moltaro.Lattice.Engine.Locks;

// A connection ends once. Its gate orders registration, release and end.
// Publication may enter the gate under the writes lock. The gate can enter
// a name segment, never the writes lock. No segment calls back into this gate.
internal sealed class MasterLockConnection(AdvisoryLocks locks, PositionClock clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ulong, MasterClaim> _claims = [];
    private readonly HashSet<Task> _attempts = [];
    private ulong _last;
    private Task? _ended;

    public bool TryRegister(ForwardedOrigin origin)
    {
        lock (_gate)
        {
            if (_ended is not null)
            {
                return false;
            }

            var attempt = new ForwardedAttempt(Settled);
            _attempts.Add(attempt.Settlement);
            origin.Attempt = attempt;
            return true;
        }
    }

    private void Settled(Task attempt)
    {
        lock (_gate)
        {
            _attempts.Remove(attempt);
        }
    }

    public ValueTask<LockReply> AcceptAsync(LockRequest request)
    {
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
                var claim = new MasterClaim(locks, clock, request);
                _claims.Add(id, claim);
                return ReplyAsync(id, claim);
            }

            if (!_claims.TryGetValue(id, out var existing))
            {
                return ValueTask.FromResult(new LockReply(LockReplyKindEnum.Retired, id));
            }

            return new ValueTask<LockReply>(RetireAsync(id, existing));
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

                _claims.Remove(id);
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
            var earlier = noGrant ? Task.CompletedTask : _ended ?? Task.WhenAll(_attempts);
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
                        _claims.Remove(id);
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
                _claims.Remove(id);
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

            _ended = Task.WhenAll(_attempts);
            foreach (var (id, claim) in _claims.ToArray())
            {
                _ = RetireAsync(id, claim);
            }
        }
    }
}
