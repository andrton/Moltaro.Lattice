namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// How a master becomes Faulted.
internal enum FaultKindEnum
{
    // Durable: its store gives no answer to a commit and none to the questions after it, until the recovery wait is over.
    SilentStore,

    // Durable: another master has taken its store, which it learns from a check of its leadership while nobody writes.
    ReplacedMaster,

    // MemoryOnly: a publication failed.
    FailedPublication,
}
