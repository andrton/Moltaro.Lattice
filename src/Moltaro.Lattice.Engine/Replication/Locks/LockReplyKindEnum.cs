namespace Moltaro.Lattice.Replication.Locks;

internal enum LockReplyKindEnum : byte
{
    Granted = 1,
    Busy = 2,
    Retired = 3,
    Unavailable = 4,
}
