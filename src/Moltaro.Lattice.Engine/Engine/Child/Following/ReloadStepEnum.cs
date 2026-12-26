namespace Moltaro.Lattice.Engine.Child.Following;

// The moments of a child that loads the database again at which a test can hold it, in their order
// (EngineTestInputs.AtReloadStep).
internal enum ReloadStepEnum
{
    // The first frame of the new load has come, and the child has left Ready. Its old load is marked and takes no read
    // any more. Reads that were inside it still read.
    Marked = 1,

    // Every read has left the old load, for good. Its memory stands.
    Swept = 2,

    // The memory of the old load has gone, native and managed, with its budget. Nothing of the new load is there.
    Freed = 3,

    // The new load is whole and has caught up. No read reaches it yet.
    CaughtUp = 4,

    // The sets have the tables of the new load. The child is not Ready yet.
    Published = 5,

    // The memory did not hold the new load. What had come of it has gone, and the child is about to try once more.
    Refused = 6,
}
