using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication.Locks;

namespace Moltaro.Lattice.Engine.Locks;

internal sealed class ChildLockConnection
{
    public ChildLockConnection(LatticeDatabaseOptions options, PositionClock clock, TimeProvider time,
        Action notifySender, Action retire) => throw new NotSupportedException();

    public ValueTask<ILatticeLockHandle?> AcquireAsync(string name, LatticeLockModeEnum mode,
        TimeSpan timeout, bool tryOnly, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public bool TryDequeue(out LockRequest request) => throw new NotSupportedException();

    public void Receive(LockReply reply) => throw new NotSupportedException();

    public void End() => throw new NotSupportedException();
}
