using Moltaro.Lattice.Engine.Positions;

namespace Moltaro.Lattice.Engine.Writes;

// The persistence step of a MemoryOnly database: it makes nothing durable and completes at once, and it
// gives a group the sequences after the last published one, as a durable commit does (IPersistence;
// docs/design/milestone-1-engine-contract.md, "Write coordinator and revision semantics"). The commit
// stage calls it for one group at a time, under the lock of the writes (WriteCoordinator), and publishes
// that group before it calls it again, so the clock's sequence is the last one given.
internal sealed class MemoryOnlyPersistence(PositionClock clock) : IPersistence
{
    public ValueTask<CommitOutcome> CommitAsync(CommitGroup group, CancellationToken cancellationToken) =>
        new(new CommitOutcome(clock.Sequence + 1));
}
