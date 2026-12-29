namespace Moltaro.Lattice.Engine.Writes;

// WriteCoordinator and its MemoryRefusal change a write's state under the lock of the writes.
// A write prepared and published in its own call passes through the queue without waiting.
internal enum PendingWriteStateEnum
{
    // Waits behind an earlier write of its entity that has not completed, first in first out: it is in
    // the chain of that entity (PendingWrite.EarlierOfEntity), whose first write is prepared and not
    // published yet, or itself waits — deferred, or in the resolution of a refusal of the arena — and
    // it holds nothing in the engine.
    Chained = 1,

    // Deferred while an earlier write the arena refused is resolved: it is in the deferred list, first in
    // first out, and holds nothing in the engine.
    Deferred = 2,

    // Refused by the arena twice, it waits for every write admitted before it to complete (step 1 of
    // its resolution). It holds nothing in the engine.
    WaitingForEarlier = 3,

    // Refused by the arena twice and the oldest write, it is the write being resolved and waits for the
    // writes prepared and not published yet to be published (step 2). It holds nothing in the engine.
    WaitingForPreparedWrites = 4,

    // Refused by the arena twice and resolved: a thread waits, outside every lock, for the reads that
    // hold retired memory, and then tries it once more (step 3). It holds nothing in the engine.
    WaitingForReads = 5,

    // Prepared, with everything its publication needs, and in the queue of the writes that wait for the
    // persistence step.
    Prepared = 6,

    // In the group handed to the persistence step: from here on it gets its real outcome. Its caller can have been told
    // before that the outcome is unknown (ToldGroup).
    Dispatched = 7,

    // It has its outcome, or is about to be given it: it holds nothing of the coordinator any more.
    Completed = 8,

    // Waits for one other write (PendingWrite.Holder): the latest earlier write that shares an entity with
    // it, when either of the two is a write batch; or the one prepared and unpublished write of another entity
    // that claims a value of a unique index the write sets or moves, or that frees one a published root
    // holds. It is in the list of the writes that wait for another write, first in first out, stays the head
    // of the chain of its entity, and holds nothing in the engine. It is started again from the beginning
    // once that write completes, whatever it completes as.
    WaitingForWrite = 9,

    // A durable retry or forwarded request waiting for its receipt lookup can be withdrawn
    // immediately. One whose lookup runs, or a new write whose OperationSubmitting runs, sees its
    // cancellation when that returns.
    AwaitingAdmission = 10,
    Admitting = 11,
}
