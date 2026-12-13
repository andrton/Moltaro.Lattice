namespace Moltaro.Lattice.Engine.Child.Following;

// Test evidence taken at an actual pause, after rollback. A receiving pause leaves the current
// frame unconsumed. Sequence is zero for a reply, which has no transaction sequence of its own.
// ReceivedFrames counts only transaction frames. A preparing pause owns the complete transaction.
internal readonly record struct ChildPressureSample(
    ulong Sequence,
    LatticeLimitEnum Limit,
    bool DuringReceive,
    int ReceivedFrames);
