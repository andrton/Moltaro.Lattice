namespace Moltaro.Lattice.Engine.Locks;

// One name, protected by the owning manager's gate.
internal sealed class LockQueue
{
    public LinkedList<LockWaiter> Waiting { get; } = new();
    public HashSet<LockHandle> Holders { get; } = [];
    public bool Exclusive { get; private set; }

    public bool Compatible(LatticeLockModeEnum mode) =>
        Holders.Count == 0 || (!Exclusive && mode == LatticeLockModeEnum.Shared);

    public LockHandle Grant(AdvisoryLocks owner, string name, LatticeLockModeEnum mode, MasterClaim? remote)
    {
        var handle = new LockHandle(owner, name, mode);
        Holders.Add(handle);
        Exclusive = mode == LatticeLockModeEnum.Exclusive;
        remote?.Granted();
        return handle;
    }
}
