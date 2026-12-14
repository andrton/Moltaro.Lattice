namespace Moltaro.Lattice.Engine.Writes;

// The commit step for MemoryOnly. MemoryOnlyPersistence assigns positions immediately.
// Tests and measurements can inject HeldPersistence from Moltaro.Lattice.Measurements
// through EngineDatabase.Create to hold a group while later writes prepare and queue.
// Durable commits go through ILatticePersistenceSession outside the write lock.
internal interface IPersistence
{
    // Assigns the group's positions before publication.
    //
    // Called under the lock of the writes. The call itself only takes the group: it does not block,
    // performs no I/O and runs no code that waits; whatever takes time is behind the task it returns. A
    // task that is already completed means the group is committed, and the caller publishes it in the
    // same hold. The group and its list belong to the commit stage and are reused: the persistence reads
    // them until its task completes and keeps no reference afterwards. The commit stage may call
    // CommitAsync for the next group on the thread that completes the task of the previous one, from
    // inside that completion, so a persistence completes the task of a group outside every lock of its own
    // and never from inside a call of CommitAsync.
    //
    // The call is the dispatch of the writes of the group: the moment the commit stage has taken them
    // into the group and hands it to the persistence step (docs/decisions/mutation-commands.md,
    // "Cancellation at the commit boundary"). Before it, a write whose token is cancelled is withdrawn,
    // releases what it prepared and ends in OperationCanceledException. From it on, the call of the
    // write returns its real outcome and its token is not looked at. The writes of the group take
    // consecutive positions from CommitOutcome.FirstSequence, in the order of the group, which for one
    // entity is the order of admission; a delete of an absent key takes a position as any write does.
    ValueTask<CommitOutcome> CommitAsync(CommitGroup group, CancellationToken cancellationToken);
}
