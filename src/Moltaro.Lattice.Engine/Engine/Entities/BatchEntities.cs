using Moltaro.Lattice.Access.Batches;

namespace Moltaro.Lattice.Engine.Entities;

// The entities of a write batch, compared as one entity by EntityComparer: a plain set, a working object of
// the batch under the estimate its members already hold (docs/design/storage-and-maintenance.md,
// "The memory budget"). The write coordinator asks it whether another write shares an entity with the batch
// (Writes.PendingWrite.SharesEntityWith), and the receiver of a child's connection refuses a forwarded batch
// that names an entity twice by it (Children.RequestReceiver). It is made before the batch is admitted,
// outside every lock, and not changed afterwards, so any thread may read it.
internal sealed class BatchEntities(int capacity, BatchInputCharge? charge = null)
    : HashSet<(EntityTable Table, EntityKey Key)>(capacity, EntityComparer.Instance)
{
    // The charge of the input of a batch made on this instance, which holds more than its call when the caller is told that
    // the outcome is unknown (Writes.ToldGroup); null for one a child forwarded, whose request has its own.
    public BatchInputCharge? Charge => charge;
}
