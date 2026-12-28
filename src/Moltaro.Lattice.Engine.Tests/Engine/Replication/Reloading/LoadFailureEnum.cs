namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// What ends the loads of FailingLoads, once each of them has begun.
internal enum LoadFailureEnum
{
    // The check of the first entities is wrong.
    DamagedFrame = 1,

    // The first entities have the number of another frame.
    MisplacedFrame = 2,

    // The schema breaks off in a frame that is whole.
    ShortSchema = 3,

    // The change made while the entities were sent breaks off in a frame that is whole.
    ShortChange = 4,

    // The load ends at a position before the one the child had shown.
    EndBeforeWhatWasShown = 5,

    // The child itself fails.
    DefectOfTheChild = 6,
}
