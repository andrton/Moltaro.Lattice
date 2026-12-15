namespace Moltaro.Lattice.Replication.Locks;

internal readonly record struct LockReply(LockReplyKindEnum Kind, ulong Id, LatticePosition Position = default);
