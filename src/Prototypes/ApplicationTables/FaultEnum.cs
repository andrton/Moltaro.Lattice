namespace ApplicationTables;

internal enum FaultEnum
{
    None,

    // The lock is gone after the calculation, and the operation goes on without noticing.
    LosesLock,

    // The process stops before the commit.
    StopsBeforeCommit,

    // The process stops after the commit, before anybody heard of the change.
    StopsAfterCommit,
}
