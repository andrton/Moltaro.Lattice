using System.Buffers;

namespace Moltaro.Lattice;

/// <summary>
/// Holds exclusive leadership of one store for the lifetime of an open Durable master.
/// The engine closes the session once, including when startup fails after acquisition.
/// </summary>
/// <remarks>
/// The engine serializes calls, including enumeration, with one exception: it saves the
/// base (<see cref="SaveBaseAsync"/> and <see cref="MoveBaseAsync"/>, one call at a time)
/// while another call may be in progress. It supplies IDs from this store's history.
/// Compare IDs exactly. Borrow inputs only until the call completes.
/// The engine alone interprets admission state, outcomes, effects and saved roots. Each
/// commit checks the session's leadership number under a shared lock held through commit,
/// and so does every transaction that saves the base.
/// Access database control, generation state and receipts in that order.
/// </remarks>
public interface ILatticePersistenceSession
{
    /// <summary>
    /// The complete stored catalog. The session owns these bytes and keeps them stable
    /// until close completes.
    /// </summary>
    ReadOnlyMemory<byte> Catalog { get; }

    /// <summary>
    /// The committed state captured when taking leadership. The session keeps this
    /// snapshot unchanged until close, even after subsequent writes.
    /// </summary>
    LatticePersistenceHead HeadAtOpen { get; }

    /// <summary>
    /// Commits one group in one transaction: checks leadership and the expected sequence,
    /// replaces the admission state, inserts a receipt for every decision, appends the
    /// journal entry of every success and advances both counters. Assign consecutive
    /// positions in input order to successes only, starting immediately after the expected
    /// sequence. Preserve each fingerprint and both UTC times to the tick. An empty group
    /// replaces only the admission state.
    /// </summary>
    /// <remarks>
    /// Either everything commits or nothing does. Send the transaction with its commit in
    /// one round trip, so that a check that fails rolls the whole group back. Never replace
    /// an existing receipt: an operation that already has one fails the group.
    /// </remarks>
    /// <param name="expectedSequence">Last committed sequence before this group.</param>
    /// <param name="lastRootId">Last allocated root ID after this group. Unchanged without a success.</param>
    /// <param name="admissionState">Opaque engine metadata that replaces the stored state.</param>
    /// <param name="decisions">Distinct operations, each committed or rejected, in position order.</param>
    /// <param name="cancellationToken">Bounds this attempt independently of write callers.</param>
    /// <returns>The final committed sequence.</returns>
    /// <exception cref="ArgumentException">
    /// The group contains the same ID twice or a fingerprint does not contain exactly 32 bytes.
    /// </exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> when nothing committed, including an
    /// existing receipt, a failed check, lost leadership, a counter rewind or an overflow.
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/> if the commit is uncertain, even
    /// when cancelled.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with certainty that nothing committed.</exception>
    ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns an owned snapshot of the stored receipt or null for a confirmed absence.
    /// The engine checks expiry and compares the fingerprint on a repeat.
    /// </summary>
    /// <exception cref="LatticeException"><see cref="LatticeErrorEnum.Unavailable"/> if lookup failed.</exception>
    /// <exception cref="OperationCanceledException">Lookup was cancelled.</exception>
    ValueTask<LatticePersistenceReceipt?> FindReceiptAsync(
        LatticeOperationId operationId, CancellationToken cancellationToken);

    /// <summary>
    /// Streams every journal entry after <paramref name="afterSequence"/> through
    /// <paramref name="throughSequence"/> inclusive, in order without gaps.
    /// Consume each payload before advancing or disposing the enumerator.
    /// </summary>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> if the interval cannot be read in full.
    /// </exception>
    /// <exception cref="OperationCanceledException">Reading was cancelled.</exception>
    IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
        ulong afterSequence, ulong throughSequence, CancellationToken cancellationToken);

    /// <summary>
    /// Streams the image of every root of the saved base once, in any order: every root
    /// saved and not removed, including roots a checkpoint saved without moving the base
    /// position. Consume each image before advancing or disposing the enumerator. The
    /// engine reads the base at open, before the journal.
    /// </summary>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> if the base cannot be read in full.
    /// </exception>
    /// <exception cref="OperationCanceledException">Reading was cancelled.</exception>
    IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Saves part of a checkpoint in one transaction that checks leadership: removes the
    /// row of every root ID given, then stores each root as the row of its entity type and
    /// key, replacing the row of an equal key whichever lifetime wrote it. Within one call
    /// a later root of a key replaces an earlier one. The base position does not move.
    /// </summary>
    /// <remarks>
    /// A removal names a lifetime, not a key: it never removes the row of a later lifetime
    /// of the same key. The engine never passes a root whose ID is among the removals of the
    /// same call, so the order in which a store applies the two within one call does not
    /// matter. Saves and moves take effect in the order the engine makes them: one that
    /// follows a call reported as <see cref="LatticeErrorEnum.IndeterminateOutcome"/> waits
    /// until that transaction can no longer commit, so a removal never misses a row an
    /// earlier save commits afterwards.
    /// </remarks>
    /// <param name="removedRootIds">Stored root IDs whose rows are removed. An ID without a row is ignored.</param>
    /// <param name="roots">Roots to store, with distinct root IDs, none of them among the removed ones.</param>
    /// <param name="cancellationToken">Bounds this attempt.</param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> when nothing changed, including lost
    /// leadership. <see cref="LatticeErrorEnum.IndeterminateOutcome"/> if the transaction
    /// may have committed.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with certainty that nothing changed.</exception>
    ValueTask SaveBaseAsync(
        ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves the base position once every root of a checkpoint is saved, in one transaction
    /// that checks leadership, and stores the state with it. The position never moves back
    /// and never passes the committed sequence. Afterwards the provider may discard journal
    /// entries at or below the position; receipts keep their own retention.
    /// </summary>
    /// <param name="sequence">The new base position.</param>
    /// <param name="state">Opaque engine metadata that replaces the stored base state.</param>
    /// <param name="cancellationToken">Bounds this attempt.</param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the position did not move, including
    /// lost leadership, a position below the stored one or past the committed sequence.
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/> if the move may have committed.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with certainty that the position did not move.</exception>
    ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken);

    /// <summary>
    /// Releases leadership and all session resources before completing. On cancellation,
    /// even at entry, discard the leadership connection immediately. Never return a live
    /// leadership connection to a pool.
    /// </summary>
    /// <exception cref="OperationCanceledException">Graceful release was cancelled.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> if graceful release failed.
    /// </exception>
    ValueTask CloseAsync(CancellationToken cancellationToken);
}
