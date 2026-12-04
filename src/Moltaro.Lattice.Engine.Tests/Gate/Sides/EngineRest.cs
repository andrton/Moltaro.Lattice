namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// What the engine side showed when its footprint was read, after it settled: the native component of the
// footprint, the bytes the independent counting allocator granted and had not had returned, the bytes of
// the segments the arena counts and of those the budget counts as granted, and what was retired,
// prepared, queued or pending delivery. Only equalities and zeros are asserted of it, never a size.
internal sealed record EngineRest(
    long FootprintNativeBytes,
    long AllocatorHeldBytes,
    long ArenaSegmentBytes,
    long BudgetGrantedBytes,
    long RetiredBytes,
    long PreparedBytes,
    long RetiredIndexBytes,
    int QueuedWrites,
    long PendingDeliveryBytes);
