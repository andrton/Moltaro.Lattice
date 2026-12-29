using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Writes;

// The end of DurableStore.CommitAsync for a group that may be in the store, which answers and does not confirm: what
// DurableStore.SettleAsync needs to settle it. An exception, so that a group the store confirms pays nothing for it. It
// never leaves the coordinator.
internal sealed class UnsettledGroupException(AdmissionState state, LatticeOperationId first, StoreRecovery recovery)
    : Exception("The store does not confirm the group.", recovery.Reason)
{
    // The state the group was sent with.
    public AdmissionState State => state;

    // The first operation of the group: its receipt stands for the whole transaction.
    public LatticeOperationId First => first;

    // The windows go on in it, with their pauses.
    public StoreRecovery Recovery => recovery;
}
