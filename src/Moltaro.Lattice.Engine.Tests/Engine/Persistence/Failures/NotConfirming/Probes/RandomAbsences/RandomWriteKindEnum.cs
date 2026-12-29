namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes.RandomAbsences;

internal enum RandomWriteKindEnum
{
    Insert,
    Upsert,
    Replace,
    Delete,
    Batch,

    // An upsert of a counter under its exclusive lock: one more than the count its caller has just read.
    Increment,
}
