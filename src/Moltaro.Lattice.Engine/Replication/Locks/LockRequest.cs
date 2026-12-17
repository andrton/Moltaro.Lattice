namespace Moltaro.Lattice.Replication.Locks;

internal readonly record struct LockRequest(
    LockRequestKindEnum Kind,
    ulong Id,
    string? Name = null,
    LatticeLockModeEnum Mode = default,
    TimeSpan Timeout = default);
