namespace Moltaro.Lattice;

/// <summary>
/// Holds exclusive leadership of one store for the lifetime of an open Durable master.
/// The engine closes the session once, including when startup fails after acquisition.
/// </summary>
/// <remarks>
/// The engine serializes calls, including enumeration, and supplies IDs from this
/// store's history. Compare IDs exactly. Borrow inputs only until the call completes.
/// The engine alone interprets admission state, outcomes and effects. Each mutation
/// checks the session's leadership number under a shared lock held through commit.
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
    /// Atomically replaces the complete admission state and inserts the supplied
    /// pending receipts before any effects can be dispatched. An empty group updates
    /// only the state. Preserve each fingerprint and both UTC times to the tick.
    /// </summary>
    /// <returns>
    /// True after commit. A duplicate ID gives false after rolling back the whole
    /// group, including the state change. Never replace an existing receipt.
    /// </returns>
    /// <exception cref="ArgumentException">A fingerprint does not contain exactly 32 bytes.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> on definite storage failure or
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/> if commit is uncertain,
    /// even when cancelled.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with certainty that nothing committed.</exception>
    ValueTask<bool> AdmitAsync(
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceAdmission> admissions,
        CancellationToken cancellationToken);

    /// <summary>
    /// Verifies the current sequence and all pending receipts, then commits the
    /// journal entries, terminal receipts and both counters in one transaction.
    /// Assign consecutive positions in input order to successes only, starting
    /// immediately after the expected sequence. Refusals alone advance neither counter.
    /// </summary>
    /// <param name="expectedSequence">Last committed sequence before this group.</param>
    /// <param name="lastRootId">Last allocated root ID after this group.</param>
    /// <param name="decisions">A nonempty group of distinct pending operations.</param>
    /// <param name="cancellationToken">Bounds this attempt independently of write callers.</param>
    /// <returns>The final committed sequence.</returns>
    /// <exception cref="ArgumentException">The group is empty or contains the same ID twice.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> on definite failure, including a failed
    /// check, counter rewind or overflow. <see cref="LatticeErrorEnum.IndeterminateOutcome"/>
    /// if commit is uncertain, even when cancelled.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with certainty that nothing committed.</exception>
    ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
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
