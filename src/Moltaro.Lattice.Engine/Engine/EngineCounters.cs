using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine;

// What the engine of one database holds, as one value taken at one moment, for the tests and,
// once the engine has them, for diagnostics. After a write that failed validation or was refused,
// nothing of it is left in any counter, so that a refusal is seen to have no effect. Each member says
// what it counts beside it.
//
// Memory that a read could still reach when a write replaced or removed it is retired, not freed,
// and is freed once the reads that could reach it have left (arena protocol, "Deferred reclamation,
// 16 November 2026"); EngineDatabase.DrainRetired frees what no read in progress can reach. The
// counters are written under the lock of the writes, under which they are read.
internal readonly record struct EngineCounters(
    // The counters of the arena of the database, as ArenaCounters describes them. At rest, PreparedBytes
    // can include the standing index reserves (docs/design/ordered-index.md, "The standing reserve") and
    // epoch-safe collection lookup spares. RetiredBytes and RetiredIndexBytes count storage detached by a
    // write or relocation while readers could still reach it. A complete drain without active readers
    // reduces both retired counts to zero.
    ArenaCounters Arena,
    // What the engine holds for the primary index, in bytes, backing governed by the instance budget.
    long PrimaryIndexBytes,
    // The replaced tables of the primary index that are not freed yet, in bytes counted as
    // PrimaryIndexBytes counts a table.
    long RetiredIndexBytes,
    // The table being built while the primary index grows, before it replaces the old one, in bytes
    // counted in the same way. The publishing thread builds it within the insert that needs the room,
    // and the counters are taken between two writes, so it reads 0 here.
    long ReplacementIndexBytes,
    // The count of the table of root entries, the slots that hold a lifetime (RootTable.Count); the entry
    // of a deleted root is counted until it is released. After the deletes have returned and a drain with
    // no read in progress, it holds no entry of a deleted entity.
    int RootEntries,
    // The sequence of the last published position, 0 for a database without a write and 1 after the
    // first. The public API shows positions only; a test of the engine reads the number here.
    long PublishedSequence,
    // Of the write coordinator (Writes.WriteCoordinator), whose waiting writes are counted in the memory
    // budget as the prepared capacity of the arena, Arena.PreparedBytes, with no second figure of queued
    // bytes: a current number, the writes admitted and not yet completed: being prepared, prepared and
    // waiting for the persistence step, in the persistence step, or waiting behind an earlier write of
    // their entity, held back or resolved after a refusal of the arena. It is 0 when every call of a write
    // has returned.
    int QueuedWrites,
    // The most writes one commit group held since the open, at most CommitGroup.MaxOperations. In
    // MemoryOnly, whose persistence step completes at once, a write is published in the hold of its call,
    // in a group of one; the exception is the end of the resolution of a write the arena refused twice,
    // after which the writes it held back are prepared in one hold and published as one group, so this
    // can be above 1 there too.
    int LargestCommitGroup,
    // The most bytes of PreparedWrite.EncodedSize one commit group held since the open, at most
    // CommitGroup.MaxEncodedSize unless a larger write formed a group alone. The two maxima are taken
    // independently of each other, and a lone large write is a group of one that counts in both.
    long LargestCommitGroupBytes,
    // The memory budget in force, in bytes, fixed when the instance opened: the
    // LatticeDatabaseOptions.MemoryLimit that was given, or half of
    // GC.GetGCMemoryInfo().TotalAvailableMemoryBytes and never less than one segment when none was, so
    // that a test can state the default. When a test gave the options of the arena (EngineTestInputs.Arena)
    // the test's limit applies to the instance. Physical segment capacity, retained managed backing and
    // work in progress are governed by the same admission limit.
    long MemoryLimit,
    // Of the children of a master (Delivery.DeliveryTail), 0 on a master that no child is connected to or
    // loads from, and on a child: the captures registered and not ended, one for each child from the hold
    // that takes its start position until its capture has copied its last root and taken its end position.
    int ActiveCaptures,
    // The bytes of the committed transactions the master holds for its children that some child has not
    // applied: what it appended to the tail less what it released once every child had applied it, in
    // bytes of transactions, not of the capacity of the blocks that hold them; 0 once every child has
    // applied everything, with no child, and on a child. The blocks themselves are managed memory outside the
    // admission budget of the instance. The physical delivery capacity is measured independently.
    long PendingDeliveryBytes,
    // The entries of the text table (Storage.Text.TextTable), the texts of Dictionary fields that a block
    // refers to, live, retired and not freed yet, or prepared; an entry whose last reference goes leaves
    // at once. 0 with no Dictionary text, and after a drain with no read in progress once every such text
    // was deleted. The bytes of the entries themselves are bytes of the arena, in its counters: an entry is
    // live, or prepared while no published block refers to it yet, and never retired on its own.
    int TextEntries,
    // What the memory budget charges for the text table (Storage.Text.TextTable): the bytes of the arrays it
    // holds and reports to the inspection of the instance, the leaves of its locator and their branches, the
    // pages of its writer entries and their branches, and the pages of its active and its old bucket set and
    // their branches, each charged by MemoryBudget.ArrayBytes. No object is counted. A leaf or a branch of the
    // locator that a change replaced or dropped is not counted here: it waits for the reads among the arrays
    // released after them (docs/design/storage-and-maintenance.md, "The memory budget").
    long TextTableBytes);
