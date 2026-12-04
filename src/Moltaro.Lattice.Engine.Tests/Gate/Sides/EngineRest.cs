namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// What the engine side showed when its footprint was read, after it settled: the native component of the
// footprint, the bytes the independent counting allocator granted and had not had returned, the bytes of
// the segments the arena counts and of those the budget counts as granted, what was retired, prepared,
// queued or pending delivery, and the nodes the pools of the indexes hold as their standing reserve. Only
// equalities and zeros are asserted of it, never a size.
internal sealed record EngineRest(
    long FootprintNativeBytes,
    long AllocatorHeldBytes,
    long ArenaSegmentBytes,
    long BudgetGrantedBytes,
    long RetiredBytes,
    long PreparedBytes,
    long ReservedNodeBytes,
    long RetiredIndexBytes,
    int QueuedWrites,
    long PendingDeliveryBytes);
