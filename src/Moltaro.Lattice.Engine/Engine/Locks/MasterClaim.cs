using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication.Locks;

namespace Moltaro.Lattice.Engine.Locks;

// A queued grant samples the position under the name's gate. Its completion
// publishes that value to the connection, however late the reply is sent.
internal sealed class MasterClaim
{
    private readonly PositionClock _clock;

    public MasterClaim(AdvisoryLocks locks, PositionClock clock, LockRequest request)
    {
        _clock = clock;
        Outcome = locks.Request(request.Name!, request.Mode, request.Timeout, Cancellation.Token, this).AsTask();
    }

    public CancellationTokenSource Cancellation { get; } = new();
    public Task<ILatticeLockHandle?> Outcome { get; }
    public LatticePosition Position { get; private set; }
    public Task<LockReply>? Retirement { get; set; }
    public long Charged { get; set; }

    public void Granted() => Position = _clock.Position;
}
