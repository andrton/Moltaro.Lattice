namespace Moltaro.Lattice.Measurements.Workload;

// The calls of one cycle of the write trace: single-root calls, judged against the small-write target,
// and the two-root batch, reported as its own class without a threshold.
internal enum WriteCallKindEnum
{
    // A partial update of one user that assigns one field.
    UserAssignment,

    // A save of one whole setting.
    SettingSave,

    // A write batch that assigns one field of a user and one of a group, atomic for both.
    UserGroupBatch,
}
