using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication.Locks;

namespace Moltaro.Lattice.Engine.Locks;

internal sealed class MasterLockConnection
{
    public MasterLockConnection(AdvisoryLocks locks, PositionClock clock) =>
        throw new NotSupportedException();

    public bool TryRegister(ForwardedOrigin origin) =>
        throw new NotSupportedException();

    public ValueTask<LockReply> AcceptAsync(LockRequest request) =>
        throw new NotSupportedException();

    public void End() => throw new NotSupportedException();
}
