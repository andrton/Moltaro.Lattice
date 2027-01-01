using System.Buffers;

namespace Moltaro.Lattice;

/// <summary>
/// Holds exclusive leadership of one store for the lifetime of an open Durable master.
/// The engine closes the session once, including when startup fails after acquisition.
/// </summary>
/// <remarks>
/// <para>
/// Apart from a call it has given up (below), the engine serializes calls, including
/// enumeration, with one exception: it saves the base (<see cref="SaveBaseAsync"/> and
/// <see cref="MoveBaseAsync"/>) and reads the journal for it (<see cref="ReadJournalAsync"/>),
/// one of these calls at a time, while another call may be in progress. It supplies IDs from
/// this store's history.
/// Compare IDs exactly. Borrow the inputs of a call only until its task ends.
/// The engine alone interprets admission state, outcomes, effects and saved roots. Each
/// commit checks the session's leadership number under a shared lock held through commit,
/// and so does every transaction that saves or moves the base.
/// Access database control, generation state and receipts in that order.
/// </para>
/// <para>
/// The engine waits for one call at a time, the calls for the base apart, and it can give one up.
/// Once the token of a commit, a lookup, a removal of receipts, a confirmation of the leadership, a
/// save or a move of the base, or a read of the journal for a checkpoint has fired, it may stop
/// waiting and make its next call beside that one, or close the session. A call given up uses no
/// connection but its own, which goes with the call. It changes nothing of the session, and its
/// result counts for nothing, a success as little as a failure, with the one exception below. What
/// it was given stays as it is until its task ends, also past the close. Of these calls only a
/// commit and a save may outlast their token, because what they were given can still be on its way
/// to the store. The others return as soon as their token fires, and let their connection go
/// behind them. So a lookup sends a copy of the IDs it was given, and a move a copy of the state.
/// </para>
/// <para>
/// The exception is a commit that was given up and then ends with
/// <see cref="LatticeErrorEnum.Unavailable"/>, the definite rejection described below: nothing of that
/// transaction took effect, and nothing of it can. While the outcome of the group is still open, the
/// engine takes this rejection for it and does not send the group again. A rejection that it hears
/// after it has sent the group once more, or after it has told the callers an outcome, counts for
/// nothing.
/// </para>
/// <para>
/// An open gives up its reads of the base and of the journal and its first commit in the same way, and
/// closes the session beside them. The close itself is given up at most one
/// <see cref="LatticeDatabaseOptions.PersistenceAttemptTimeout"/> after its token fired. The
/// engine makes no new call after the close, but one that it had given up before can still begin then.
/// </para>
/// <para>
/// The engine starts each call, though not each step of an enumeration, on a thread of the thread
/// pool or on the thread on which the task of the call before completes. A call should not block
/// that thread: let it wait for the store asynchronously. A call that blocks is given up as any
/// other, but until it returns it keeps the thread, and can delay callers whose writes are stored
/// already. The engine goes on inside the completion of a task and may start its next call there.
/// So complete a task outside your own locks, and not on a thread that your calls need: a call that
/// blocked the only thread on which its own answer can arrive would never end.
/// </para>
/// <para>
/// A call can begin after it was given up, also after the close. So each call but the close looks at its
/// token before it touches anything of the session: one whose token has fired by then sends nothing, notes nothing
/// and takes no connection. That look, the taking of its connection and the note that a commit is
/// in doubt are one step, which the next call cannot come between.
/// </para>
/// <para>
/// A session goes on only on a store that holds everything it saw confirmed: every commit,
/// and every transaction of the base. A checkpoint copies only what changed since what was
/// confirmed and forgets what it has saved, and a failover to a standby that was behind can
/// lose either. On such a store the next checkpoint would pass over the changes that were
/// lost, or save the states of a lost commit, and the store would return old values or no
/// longer open. So a call that saves or moves the base ends with
/// <see cref="LatticeErrorEnum.LeadershipLost"/> when the store no longer holds something this
/// session had seen confirmed when the call began, and <see cref="ConfirmLeadershipAsync"/>
/// returns false. The store may hold more: commits run beside a save, and a transaction whose
/// reply was lost may stand. No commit waits for a transaction of the base or for this check.
/// A connection that ended is no reason to refuse: with nothing lost, the next call may go on
/// over a new one. A call that meets the ended connection fails, and the next checkpoint
/// saves again what changed since the last confirmed position.
/// </para>
/// <para>
/// Report a success only for what the store has confirmed as durably as it is configured to.
/// PostgreSQL that waits for a synchronous standby can give up that wait and still answer with a
/// success: the commit is then on one server alone, and its outcome is unknown.
/// </para>
/// <para>
/// A call that changes the store reports its failure as one of three kinds, and the engine
/// alone decides what each means for a write:
/// </para>
/// <list type="bullet">
/// <item><description>A definite rejection, <see cref="LatticeException"/> with
/// <see cref="LatticeErrorEnum.Unavailable"/>, or <see cref="OperationCanceledException"/>:
/// nothing of the call took effect, and the engine does not send a refused group again.
/// Report it when the store said that the transaction rolled back, even if the connection ended
/// or the token fired after that. An error of the store says so only when it is known to have
/// come before the commit took effect. Report a rejection also when nothing was sent, unless the
/// connection that holds the leadership had ended, which is a loss of leadership. A token that
/// fires after something was sent proves nothing: without the store's word, report an unknown
/// outcome. If the connection that holds the leadership ended after the rejection, the next call
/// that needs it reports <see cref="LatticeErrorEnum.LeadershipLost"/>, until
/// <see cref="ConfirmLeadershipAsync"/> has taken the leadership back.</description></item>
/// <item><description>An unknown outcome, <see cref="LatticeErrorEnum.IndeterminateOutcome"/>:
/// the transaction may have committed, for example when the connection ended or the deadline
/// passed after it was sent, or the store did not confirm it. The engine settles it by its operation ID once
/// <see cref="ConfirmLeadershipAsync"/> has succeeded.</description></item>
/// <item><description>The loss of leadership, <see cref="LatticeErrorEnum.LeadershipLost"/>:
/// nothing of the call took effect, and the session no longer leads the store, because its
/// connection ended, another master advanced the leadership number, or the store no longer
/// holds everything this session saw confirmed. Report it also when a check of the leadership
/// failed and its cause cannot be read. The engine then calls
/// <see cref="ConfirmLeadershipAsync"/> and may send the same group again, so never report a
/// group that the store refused for its content this way.</description></item>
/// </list>
/// <para>
/// The engine treats any other exception from such a call as an unknown outcome. A receipt
/// lookup reports <see cref="LatticeErrorEnum.LeadershipLost"/> in the same way when the
/// connection that holds the leadership has ended.
/// </para>
/// </remarks>
public interface ILatticePersistenceSession
{
    /// <summary>
    /// The complete stored catalog. The session owns these bytes and keeps them stable
    /// until close completes.
    /// </summary>
    ReadOnlyMemory<byte> Catalog { get; }

    /// <summary>
    /// The committed state captured when taking leadership, with the leadership itself as the
    /// last entry of <see cref="LatticePersistenceHead.Leaderships"/>. The session keeps this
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
    /// <para>
    /// Note the commit as one in doubt before it is sent, and take the note back once the store
    /// has rejected it. The engine may give the commit up and call
    /// <see cref="ConfirmLeadershipAsync"/> while it is still out: without the note a commit that
    /// arrived would look like a store that is not the session's any more. One that returns after
    /// it was given up does not change what the session saw confirmed. If the store rejected it, it
    /// takes back its own note and never that of a later commit: a group that is sent again has the
    /// same counters.
    /// </para>
    /// </remarks>
    /// <param name="expectedSequence">Last committed sequence before this group.</param>
    /// <param name="lastRootId">Last allocated root ID after this group. Unchanged without a success.</param>
    /// <param name="admissionState">Opaque engine metadata that replaces the stored state.</param>
    /// <param name="decisions">Distinct operations, each committed or rejected, in position order.</param>
    /// <param name="reportProgress">
    /// Call it whenever the store has taken more of this call: a statement completed, or more bytes of a large
    /// value sent. It is cheap, never blocks and may be called from any thread; a call after the returned task
    /// completed is ignored. The engine ends the attempt through the token once
    /// <see cref="LatticeDatabaseOptions.PersistenceAttemptTimeout"/> passes without a call; a provider that never
    /// calls it has one deadline per attempt.
    /// </param>
    /// <param name="cancellationToken">Bounds this attempt independently of write callers.</param>
    /// <returns>The final committed sequence.</returns>
    /// <exception cref="ArgumentException">
    /// The group contains the same ID twice or a fingerprint does not contain exactly 32 bytes.
    /// </exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the store refused the group itself and
    /// nothing committed: an existing receipt, a counter rewind, an overflow or another check
    /// that the group failed, even if the connection ended once that was known.
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/> if the commit is uncertain, even
    /// when cancelled. <see cref="LatticeErrorEnum.LeadershipLost"/> when nothing committed because
    /// the session no longer leads: its connection had ended before anything was sent, another
    /// master advanced the leadership number, or the store no longer holds what this session
    /// committed, as after a failover to a standby that had not received a commit. Report
    /// <see cref="LatticeErrorEnum.LeadershipLost"/> also when a check that covers the
    /// leadership failed and the connection ended before the cause could be read, even if that
    /// cause was a counter rewind.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with certainty that nothing committed.</exception>
    ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
        Action reportProgress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the stored receipts of the operations given: one element for each ID, in the order
    /// of the IDs, and null for a confirmed absence. The engine checks expiry and compares the
    /// fingerprint on a repeat.
    /// </summary>
    /// <remarks>
    /// Read them all in one round trip to the store: the writes of one turn wait for the answer
    /// together. An ID given twice has the same receipt at both places, and no ID gives an empty
    /// list. The number of IDs has no limit of its own. The call fails as a whole: when one receipt
    /// cannot be read, report the failure and never a null for it, because the engine takes a null
    /// for an operation that did not commit. The receipts are owned snapshots.
    /// </remarks>
    /// <param name="operationIds">The operations to look up, in any order.</param>
    /// <param name="cancellationToken">Ends the lookup.</param>
    /// <returns>As many elements as IDs were given.</returns>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> if the store refused the lookup.
    /// <see cref="LatticeErrorEnum.LeadershipLost"/> if the connection that holds the leadership
    /// has ended, before or during the lookup.
    /// </exception>
    /// <exception cref="OperationCanceledException">Lookup was cancelled.</exception>
    ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> FindReceiptsAsync(
        ReadOnlyMemory<LatticeOperationId> operationIds, CancellationToken cancellationToken);

    /// <summary>
    /// Streams every journal entry after <paramref name="afterSequence"/> through
    /// <paramref name="throughSequence"/> inclusive, in order without gaps.
    /// Consume each payload before advancing or disposing the enumerator.
    /// </summary>
    /// <remarks>
    /// It may be called while journal entries are committed on the same session; it returns
    /// only entries committed before it began and does not delay a commit.
    /// </remarks>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> if the interval cannot be read in full.
    /// <see cref="LatticeErrorEnum.LeadershipLost"/> if a connection opened for the read finds
    /// that the session no longer leads the store, or that the store no longer holds everything
    /// this session saw confirmed. <see cref="LatticeErrorEnum.IndeterminateOutcome"/> if the store
    /// did not confirm what such a connection changes first (<see cref="SaveBaseAsync"/>).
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
    /// matter. Saves and moves take effect in the order the engine makes them: once a call
    /// that follows one reported as <see cref="LatticeErrorEnum.IndeterminateOutcome"/>, or one
    /// given up, has succeeded or changed anything, that earlier transaction can no longer commit, even when
    /// the network delivers it to the store later, so a removal never misses a row an earlier
    /// save commits afterwards. A call that failed and changed nothing, for example because it
    /// got no connection, does not have to shut it out. Waiting for a transaction still open in
    /// the store is not enough: the store has to refuse one it receives later. A count of the
    /// transactions of the base keeps this rule and finds a lost one: a new connection for the
    /// base requires at least the count the session last saw confirmed and advances it, and
    /// every save and move requires that very count and advances it. The new connection counts
    /// only once the store has confirmed that; otherwise the call it was opened for ends with
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/>.
    /// <para>
    /// A call given up that returns late, also with a success, does not raise the count the session
    /// last saw confirmed: the store would seem to have lost a transaction, and the next
    /// <see cref="ConfirmLeadershipAsync"/> would end a healthy master.
    /// </para>
    /// </remarks>
    /// <param name="removedRootIds">Stored root IDs whose rows are removed. An ID without a row is ignored.</param>
    /// <param name="roots">Roots to store, with distinct root IDs, none of them among the removed ones.</param>
    /// <param name="reportProgress">
    /// Call it whenever the store has taken more of this call, as for <see cref="CommitAsync"/>: the engine ends
    /// the attempt once <see cref="LatticeDatabaseOptions.PersistenceAttemptTimeout"/> passes without a call.
    /// </param>
    /// <param name="cancellationToken">Bounds this attempt.</param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> when nothing changed.
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/> if the transaction may have committed.
    /// <see cref="LatticeErrorEnum.LeadershipLost"/> when nothing changed because the session
    /// no longer leads, or the store no longer holds a commit or a transaction of the base that
    /// this session saw confirmed.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with certainty that nothing changed.</exception>
    ValueTask SaveBaseAsync(
        ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots,
        Action reportProgress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves the base position once every root of a checkpoint is saved, in one transaction
    /// that checks leadership, and stores the state with it. The position never moves back
    /// and never passes the committed sequence. Afterwards the provider may discard journal
    /// entries at or below the position; receipts keep their own retention.
    /// </summary>
    /// <remarks>
    /// Return with success once the store has confirmed the move, also when the token fires during
    /// what the provider does after it: a failure there does not fail the move. A move given up can
    /// still take effect until a later call for the base shuts it out (<see cref="SaveBaseAsync"/>).
    /// </remarks>
    /// <param name="sequence">The new base position.</param>
    /// <param name="state">Opaque engine metadata that replaces the stored base state.</param>
    /// <param name="cancellationToken">Bounds this attempt.</param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the position did not move, including
    /// a position below the stored one or past the committed sequence.
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/> if the move may have committed.
    /// <see cref="LatticeErrorEnum.LeadershipLost"/> when the position did not move because
    /// the session no longer leads, or the store no longer holds a commit or a transaction of the
    /// base that this session saw confirmed.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with certainty that the position did not move.</exception>
    ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken);

    /// <summary>
    /// Removes at most <paramref name="limit"/> receipts of operations whose ID belongs to a
    /// generation at or below <paramref name="throughGeneration"/>, in one transaction that
    /// checks leadership, and returns how many it removed.
    /// </summary>
    /// <remarks>
    /// Never remove a receipt of a later generation. The engine calls it only for generations
    /// it has first made durable as retired, so that a receipt missing at or below that
    /// boundary always means an expired operation; the engine guarantees that order, and the
    /// provider only obeys the bound.
    /// </remarks>
    /// <param name="throughGeneration">The last retired generation, inclusive.</param>
    /// <param name="limit">The most receipts this call removes.</param>
    /// <param name="cancellationToken">Bounds this attempt.</param>
    /// <returns>The number of receipts removed.</returns>
    /// <exception cref="ArgumentException"><paramref name="limit"/> is below 1.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> when nothing was removed.
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/> if the transaction may have committed.
    /// <see cref="LatticeErrorEnum.LeadershipLost"/> when nothing was removed because the session
    /// no longer leads.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled with certainty that nothing was removed.</exception>
    ValueTask<int> RemoveReceiptsAsync(long throughGeneration, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Confirms that this session leads the store. When its connection to the store has ended,
    /// connects again and takes the leadership back, but only while the store's leadership
    /// number is still the one this session took.
    /// </summary>
    /// <remarks>
    /// The engine calls it at <see cref="LatticeDatabaseOptions.LeadershipCheckInterval"/> and
    /// after a failure of another call, and tries again within
    /// <see cref="LatticeDatabaseOptions.PersistenceRecoveryTimeout"/>. Return true only when no
    /// transaction sent on an earlier connection of this session can still commit, so that the
    /// engine can settle an unknown outcome by reading the store, and only when the store holds
    /// everything this session saw confirmed: the counters of its last confirmed commit, or of
    /// the commit whose outcome is unknown, and every transaction of the base. The base is saved
    /// beside this call: take what was confirmed before the store is read, since a save confirmed
    /// after the store answered is not lost.
    /// <para>
    /// Over a new connection return true only once the store has confirmed, as durably as it is
    /// configured to, a commit that follows everything this session sent. Equal counters do not
    /// prove equal contents: an old primary that is started again beside the promoted standby can
    /// have counted as many commits. So while the connection that holds the leadership is open,
    /// the outcome of nothing sent before is unknown, and what is read over it is stored as
    /// durably as a confirmed commit. Refuse a server that only follows another one, with
    /// <see cref="LatticeErrorEnum.Unavailable"/>.
    /// </para>
    /// <para>
    /// The kind of the failure decides what becomes of the master once the wait is over. If each attempt
    /// ended with <see cref="LatticeErrorEnum.Unavailable"/>, the master stops. If one ended with
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/>, it goes on serving reads and asking until the
    /// store confirms. So report that one only while no other master can lead the store: it answers, and it
    /// holds exactly the leadership number of this session. That covers another connection that holds the
    /// leadership under this very number: an instance that is opening the store and has not advanced the
    /// number yet, or an earlier connection of this session that cannot be ended. With an earlier number
    /// the holder can lead, as in a store restored from a backup: that is
    /// <see cref="LatticeErrorEnum.Unavailable"/>.
    /// </para>
    /// <para>
    /// After an <see cref="LatticeErrorEnum.IndeterminateOutcome"/> the session does not lead. Until a later
    /// call returns true, <see cref="CommitAsync"/> and <see cref="FindReceiptsAsync"/> report
    /// <see cref="LatticeErrorEnum.LeadershipLost"/> and send nothing. The engine relies on it: it hands
    /// the next write to the session without asking first.
    /// </para>
    /// <para>
    /// The same commit comes before the answer that the store lost something: that old primary can
    /// also have fewer commits, or lack the open of this session, while the promoted standby lost
    /// nothing. Only one answer needs no such commit: that another master opened the store after
    /// this session, or in its place.
    /// </para>
    /// <para>
    /// A confirmation given up can still be given the leadership over its new connection. That connection
    /// never becomes the one of the session: let it go at once. If the store takes it for connected all the
    /// same, the next call may end it there, as any earlier connection of this session.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Bounds this attempt.</param>
    /// <returns>
    /// True when the session leads the store. False when another master has advanced the
    /// leadership number, or when the store confirmed that commit and lost the open of this
    /// session, a commit or a transaction of the base it saw confirmed, as after a failover to a
    /// standby that had not received it: the session can never lead again.
    /// </returns>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the store cannot be reached, or when another
    /// connection holds the leadership and the case below does not apply, as for an earlier connection of
    /// this session that this attempt ended, or on which a commit whose outcome is unknown may still
    /// arrive. A later attempt may succeed.
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/> when the store answers, no other master
    /// has it, and it did not confirm that commit: a synchronous standby is away, the store refused
    /// the commit, or the connection was lost or the attempt cancelled during it. Also when another
    /// connection holds the leadership while the leadership number is exactly the one of this session. A
    /// later attempt may succeed.
    /// </exception>
    /// <exception cref="OperationCanceledException">The attempt was cancelled before that commit was sent.</exception>
    ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Releases leadership and every resource of the session before completing, except what a commit
    /// or a save given up still uses. On cancellation, even at entry, discard the leadership connection
    /// immediately. Never return a live leadership connection to a pool.
    /// </summary>
    /// <remarks>
    /// Report a failed or cancelled release only once everything of the session is let go except what
    /// a commit or a save given up still uses: the engine does not call the session again. Do not wait for
    /// such a call: let go of what it uses when it ends. Any other call has returned at its token and let
    /// its connection go behind it. Wait for the end of that connection, no longer than the token of the
    /// close allows, so that the store is free for the next open a moment later, when the server has
    /// noticed that end.
    /// </remarks>
    /// <exception cref="OperationCanceledException">Graceful release was cancelled.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> if graceful release failed, as after the store
    /// ended the session.
    /// </exception>
    ValueTask CloseAsync(CancellationToken cancellationToken);
}
