namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.Breaker;

// What happens to a load that is held.
internal enum LoadEventEnum
{
    // Only time passes, an hour of it.
    None,

    // Both sides lose the connection.
    Lost,

    // The child loses it, and the side of the master stands.
    LostByTheChild,

    // The next send of the child fails.
    SendFailed,

    // The master hears nothing of the child for as long as it waits.
    Silent,

    // The master makes more changes than it keeps for a child.
    Outgrown,

    // The child fails by a defect of its own.
    Defect,

    ChildClosed,

    OpenCancelled,

    MasterClosed,

    LeadershipLost,
}
