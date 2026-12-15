namespace Moltaro.Lattice.Replication.Locks;

internal enum LockRequestKindEnum : byte
{
    Acquire = 1,
    Cancel = 2,
    Release = 3,
}
