namespace Moltaro.Lattice.Engine.Writes;

// A status request that waits for the turn of the store: the operation it asks for, and what the turn that looked it up
// found. Taken under the write lock (DurableAdmissions.TakeStatuses), its result set and read under the turn.
internal sealed class StatusLookup(LatticeOperationId id)
{
    public LatticeOperationId Id => id;

    // Set by the turn that takes it: a request is looked up once.
    public bool Taken { get; set; }

    // Only once the expiry is saved. Without it and a receipt nothing is known of the operation.
    public bool Expired { get; set; }

    public LatticePersistenceReceipt? Receipt { get; set; }
}
