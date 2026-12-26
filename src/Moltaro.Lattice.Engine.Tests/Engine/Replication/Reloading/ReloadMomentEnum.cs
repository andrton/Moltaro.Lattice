namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The moments of a child that loads its database again at which ReloadingNodes can hold it, in their order.
internal enum ReloadMomentEnum
{
    // It has connected again as a child that holds nothing, and its Hello has not reached the master.
    Asking = 1,

    // The master has accepted it and begun the load, and the child has not heard it.
    Answered = 2,

    // The answer has gone to the child, and nothing of the load.
    Accepted = 3,

    // The steps of the engine at the end of the old load (ReloadStepEnum).
    Marked = 4,

    Swept = 5,

    Freed = 6,

    // The entities are on their way.
    Loading = 7,

    // The child has them, and waits for a change made while they were sent.
    CatchingUp = 8,

    // The steps of the engine at the end of the new load.
    CaughtUp = 9,

    Published = 10,

    // The reload is over, and the child is Ready.
    Back = 11,
}
