using System.Diagnostics.CodeAnalysis;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access;

/// <summary>
/// The entities of one entity type as objects of a .NET class: read, enumerate, insert,
/// replace, upsert and delete. Obtained from <see cref="ILatticeDatabase.Set{TEntity}"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Reads</b> are served from local memory and return owned copies. A copy never changes
/// when the database changes, and editing a copy changes nothing in the database until it
/// is submitted by a write. Two reads share no object at any depth, but for an empty array, of
/// a Binary value or of a List, which is the one empty array of its type,
/// <see cref="Array.Empty{T}"/>, that no caller can change. Each returned entity is coherent;
/// separate reads do not share a snapshot. Only the fields declared in the schema are stored, each in the property that
/// <see cref="ILatticeDatabase.Set{TEntity}"/> binds to it; the database neither reads nor writes
/// the other properties of the class, which are get-only or marked <see cref="LatticeNotStoredAttribute"/>.
/// </para>
/// <para>
/// Every read answers from what this node has at the moment, and at once, except while a child
/// loads the database again (below). What a child has can be older than what the master has. To
/// read on any node what an earlier write left, carry the
/// <see cref="LatticeWriteResult.Position"/> of that write and wait for it once with
/// <see cref="ILatticeDatabase.WaitForPositionAsync"/>; the reads that follow on that node
/// see that position or a later one.
/// </para>
/// <para>
/// A child whose master no longer holds the changes it lacks loads the database again by itself, and
/// this set stays usable. A read during the load waits for its end. Once the load has taken longer than
/// <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/>, reads fail with
/// <see cref="LatticeErrorEnum.Unavailable"/> until it is over. No read mixes data from before the load
/// with data from after it. A write during the load is refused at once with the same error and was not
/// executed.
/// </para>
/// <para>
/// <b>Writes</b> are executed by the master, which orders conflicting writes. A write
/// completes successfully only after the master has published the change and, in Durable
/// mode, the provider has acknowledged it. A Durable master commits the operation ID,
/// request fingerprint, effects, position and result together in one transaction
/// before publication. A semantic refusal records the error without advancing the position.
/// A child uses <see cref="LatticeDatabaseOptions.SlowPeerTimeout"/>
/// from queuing the write through validation of the master's reply. On expiry or
/// disconnection it reports <see cref="LatticeErrorEnum.Unavailable"/> if it knows the
/// write could not execute. If it might have executed and the outcome is unknown, it
/// reports <see cref="LatticeErrorEnum.IndeterminateOutcome"/>. Check
/// <see cref="LatticeException.OperationId"/> with <see cref="ILatticeDatabase.GetOperationStatusAsync"/>.
/// A confirmed refusal stands.
/// </para>
/// <para>
/// <b>Versions.</b> An entity type may name one of its fields as its version in the schema,
/// see <see cref="LatticeEntityType.Version"/>. The database owns its value. Every read fills
/// the property of that field with the revision of the state it read. An insert and an upsert
/// ignore the value they are given. After a successful insert, replace or upsert the database
/// writes the new version into the entity that was passed, before the call completes; on
/// failure the entity is not changed, and a delete does not touch it. A replace, and a delete
/// given the entity, compare its version with the current revision on the master, in the same
/// ordered write: a stale version, an unset one (0, <see langword="null"/> or empty), a value
/// the database did not assign, or a missing entity fails with
/// <see cref="LatticeErrorEnum.RevisionConflict"/> and changes nothing. An upsert and a delete by
/// key check no version. An entity type without a version replaces and deletes unconditionally,
/// and its entities get no write-back.
/// </para>
/// <para>
/// <b>Repeat.</b> Every ordinary write submits a new write with its own
/// <see cref="LatticeWriteResult.OperationId"/>, even when the request is identical to an
/// earlier one. To repeat a write whose outcome is unknown, pass its ID as <c>repeatOf</c>
/// with the original inputs, the same spelling and numeric representation included. The
/// version a replace or a delete given the entity checks is part of the inputs; the version an
/// insert or an upsert ignores is not. The master returns a retained commit or refusal without
/// executing the write again; a repeat that finds the original committed writes back the version
/// that write produced. A changed input gives <see cref="LatticeErrorEnum.OperationConflict"/>,
/// an expired ID <see cref="LatticeErrorEnum.OperationExpired"/> and an ID of another database
/// history <see cref="LatticeErrorEnum.HistoryMismatch"/>. A repeat never extends the window of
/// <see cref="LatticeDatabaseOptions.OperationRetention"/>. On
/// <see cref="LatticeErrorEnum.OperationExpired"/>, reconcile the outcome before deciding on a
/// new write.
/// </para>
/// <para>
/// If about 1,000 masters opened the store and wrote to it between the original write and its
/// repeat, all within <see cref="LatticeDatabaseOptions.OperationRetention"/>, the version written
/// back does not match the entity. The next replace, or delete given the entity, then fails with
/// <see cref="LatticeErrorEnum.RevisionConflict"/>: read the entity again. It never lets a stale
/// write through.
/// </para>
/// <para>
/// An uncancelled write with valid arguments called after the database reaches
/// <see cref="LatticeDatabaseStateEnum.Closed"/> reports <see cref="ObjectDisposedException"/>
/// through the returned task. This includes writes through a set obtained earlier.
/// </para>
/// <para>
/// Writes to one entity are executed in the order their calls were made: a call that is made
/// after an earlier call has returned its task is executed after it, whether or not the earlier
/// task was awaited. Calls that race on different threads have no order between them. Writes
/// to different entities have no order beyond their positions.
/// </para>
/// <para>
/// After a confirmed commit the child waits separately for local application, so the
/// next read sees the write or a later change. If the child cannot confirm application
/// before the synchronization wait expires, or because it closes or faults, the call reports
/// <see cref="LatticeErrorEnum.SynchronizationTimeout"/> with
/// <see cref="LatticeException.CommittedPosition"/> set. The message explains why the wait
/// ended when known. Do not repeat the write. A child that loses its master during this wait
/// goes on waiting: the call succeeds when it is back in time.
/// </para>
/// <para>
/// Do not change the entity, its collections or its byte arrays until the write completes:
/// the database reads them while the call runs, and writes the version back before it
/// completes. The primary key of an entity never changes; writing an entity with another key
/// addresses another entity.
/// </para>
/// <para>
/// Supply a scalar for one key field or a <see cref="PrimaryKey"/> for several fields in
/// schema order. Both may also be supplied as an <see cref="object"/>. Each integer must
/// fit its field. A default composite key, wrong count or type, an out-of-range integer or
/// malformed text gives <see cref="ArgumentException"/> at the call, even on an asynchronous
/// write. Nothing is parsed. Saving an equal key preserves the stored spelling of every
/// key field. A different key addresses a different entity.
/// </para>
/// <para>
/// Cancellation can withdraw an attempt only before execution. Cancelling a repeat
/// leaves any earlier attempt running. A call withdrawn by its token ends in
/// <see cref="OperationCanceledException"/>: this call was withdrawn and nothing was executed.
/// A caller's token cancels only that caller: a repeat that joined the withdrawn attempt ends
/// with <see cref="LatticeErrorEnum.Unavailable"/>, and is repeated again with the same ID.
/// On a Durable master a request withdrawn before dispatch leaves nothing stored. A repeat
/// executes it once if it arrives within
/// <see cref="LatticeDatabaseOptions.OperationRetention"/>, counted from up to two minutes before its
/// ID was issued; later it is expired. Once the master dispatches the effects,
/// cancellation cannot replace the actual outcome or an indeterminate result.
/// Through a child, cancellation withdraws a queued write only until the sender takes it.
/// After that the caller waits for the outcome even if cancellation is requested.
/// </para>
/// <para>
/// Every member throws <see cref="LatticeException"/> with
/// <see cref="LatticeErrorEnum.Unavailable"/> when the database cannot serve the operation.
/// Every write additionally throws it with <see cref="LatticeErrorEnum.ValidationFailed"/>,
/// <see cref="LatticeErrorEnum.WriteRejected"/> or
/// <see cref="LatticeErrorEnum.IndeterminateOutcome"/>, and a write that creates or replaces
/// an entity with <see cref="LatticeErrorEnum.UniqueConstraintViolation"/> when another
/// entity already has its values in a unique index. Through a child a new write can also end
/// in <see cref="LatticeErrorEnum.HistoryMismatch"/>, when the child loaded a database of
/// another history while the call was under way; it was not executed. All members are safe to
/// call from several threads.
/// </para>
/// <para>
/// A write checks its arguments, such as the type of a key, which is an
/// <see cref="ArgumentException"/>, and validates the entity against the schema at every
/// depth: a field without the value it requires, a <see langword="null"/> where none is
/// allowed in a collection or an owned value, two Map keys that the key declaration holds
/// equal, or an array whose elements the runtime would read as other values, at any depth,
/// such as a <c>uint[]</c> in an <c>int[]</c> property or an <c>sbyte[]</c> in a
/// <c>byte[]</c> one, is <see cref="LatticeErrorEnum.ValidationFailed"/>. Text that is not
/// well-formed — a surrogate without its pair — is refused in the same way, at any depth, and
/// is never stored and never replaced by another character. A String or Binary value that is
/// larger than one value may be, as <see cref="LatticeFieldTypeEnum.String"/> and
/// <see cref="LatticeFieldTypeEnum.Binary"/> state, is refused at any depth. This applies
/// to collection keys, values and members as well as to fields. A collection above its
/// entry limit is refused in the same way, as <see cref="LatticeFieldTypeEnum.List"/>,
/// <see cref="LatticeFieldTypeEnum.Map"/> and <see cref="LatticeFieldTypeEnum.Set"/> state.
/// When members of a Set are equal under its declaration, the first in the order the input
/// collection gives them is kept, whatever comparer the input had. An integer
/// that a closed enum does not allow is refused in the same way. Which arrays
/// the runtime would read as other values, and that an array of a class derived from the
/// declared element type is valid, is stated at <see cref="LatticeRecord.this[string]"/>,
/// which refuses such arrays in the same way. Validation precedes the conditions of the
/// write, including whether the key exists and whether the entity has the version it carries.
/// Whether a unique index already holds a
/// value of the entity is decided after the conditions of the write, by the master, as
/// <see cref="LatticeIndex.IsUnique"/> states.
/// </para>
/// <para>
/// Each write here is atomic for its one entity. Writes that have to succeed or fail
/// together are submitted as one <see cref="ILatticeWriteBatch"/>.
/// </para>
/// </remarks>
/// <typeparam name="TEntity">The .NET class declared for the entity type in the schema.</typeparam>
public interface ILatticeSet<TEntity>
    where TEntity : class
{
    /// <summary>The entity type this set serves.</summary>
    LatticeEntityType EntityType { get; }

    /// <inheritdoc cref="ILatticeSet.CreateUpdate{TKey}"/>
    LatticeUpdate CreateUpdate<TKey>(TKey key)
        where TKey : notnull;

    /// <summary>
    /// Selects a secondary index declared for the entity type, to find entities by the
    /// values of its fields. The returned object can be kept and reused.
    /// </summary>
    /// <param name="indexName">The index name declared in the schema.</param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.BindingFailed"/>: the entity type declares no such index.
    /// </exception>
    ILatticeIndex<TEntity> Index(string indexName);

    /// <summary>Reads the entity with the given primary key from what this node has now.</summary>
    /// <typeparam name="TKey">The type of the key value.</typeparam>
    /// <param name="key">The primary key.</param>
    /// <returns>
    /// An owned copy of the entity; <see langword="null"/> when no entity has this key.
    /// </returns>
    TEntity? Get<TKey>(TKey key)
        where TKey : notnull;

    /// <summary>Reads the entity with the given primary key from what this node has now.</summary>
    /// <typeparam name="TKey">The type of the key value.</typeparam>
    /// <param name="key">The primary key.</param>
    /// <param name="entity">An owned copy of the entity, when found.</param>
    /// <returns><see langword="true"/> when the entity exists.</returns>
    bool TryGet<TKey>(TKey key, [MaybeNullWhen(false)] out TEntity entity)
        where TKey : notnull;

    /// <summary>
    /// Reads the entity with the given primary key, together with its revision, from what
    /// this node has now.
    /// </summary>
    /// <remarks>
    /// The revision is what a partial update takes as its expected revision. On an entity type
    /// with a version it is the revision the version of the returned entity shows.
    /// </remarks>
    /// <typeparam name="TKey">The type of the key value.</typeparam>
    /// <param name="key">The primary key.</param>
    /// <param name="entity">An owned copy of the entity, when found.</param>
    /// <param name="revision">The revision of exactly the returned state, when found.</param>
    /// <returns><see langword="true"/> when the entity exists.</returns>
    bool TryGet<TKey>(TKey key, [MaybeNullWhen(false)] out TEntity entity, out LatticeRevision revision)
        where TKey : notnull;

    /// <inheritdoc cref="ILatticeSet.TryView{TKey, TResult}"/>
    /// <typeparam name="TKey">The type of primary key supplied.</typeparam>
    /// <typeparam name="TView">The generated view of the set's entity class.</typeparam>
    /// <typeparam name="TResult">The type of result, independent of the view's lifetime.</typeparam>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.BindingFailed"/> if a field of the generated view disagrees
    /// with the set's schema. The viewer is skipped.
    /// </exception>
    bool TryView<TKey, TView, TResult>(TKey key, LatticeViewFunc<TView, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TKey : notnull
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct;

    /// <inheritdoc cref="ILatticeSet.TryView{TKey, TState, TResult}"/>
    /// <typeparam name="TKey">The type of primary key supplied.</typeparam>
    /// <typeparam name="TView">The generated view of the set's entity class.</typeparam>
    /// <typeparam name="TState">The type of state supplied to the viewer.</typeparam>
    /// <typeparam name="TResult">The type of result, independent of the view's lifetime.</typeparam>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.BindingFailed"/> if a field of the generated view disagrees
    /// with the set's schema. The viewer is skipped.
    /// </exception>
    bool TryView<TKey, TView, TState, TResult>(TKey key, TState state, LatticeViewFunc<TView, TState, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TKey : notnull
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct;

    /// <summary>
    /// Enumerates owned copies of all entities of the entity type from what this node has
    /// now, in no particular order, within the read limits of the database options. The
    /// order may differ between two instances that hold the same data.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The traversal is lazy and runs over live data without blocking writes; a change during
    /// the pass does not end it. The enumeration is not a snapshot. An entity that exists from
    /// the start of the pass to its end is returned exactly once, in one state that was written:
    /// the one before or the one after a replace made during the pass. An entity inserted or
    /// deleted during the pass may or may not be returned. No key is returned twice. Each new
    /// enumeration is a separate pass. The engine remembers the keys it has returned for the
    /// length of the pass, so that none is returned twice; that memory grows with the pass and
    /// is what a memory limit of a read bounds.
    /// </para>
    /// <para>
    /// Nothing is held between two steps, so an enumeration that is abandoned, disposed or
    /// not, leaves nothing behind and holds back no write. A step after the database was
    /// closed throws <see cref="ObjectDisposedException"/>; an enumeration never goes on over
    /// a closed database. Nor does it go on on a child that has loaded the database again since the
    /// enumeration began: every further step throws <see cref="LatticeErrorEnum.Unavailable"/>. The entities
    /// returned before stay valid. Enumerate again to read the new data.
    /// </para>
    /// <para>
    /// <see cref="LatticeDatabaseOptions.ReadMemoryLimit"/> and
    /// <see cref="LatticeDatabaseOptions.ReadTimeLimit"/> apply when they are set; what each
    /// counts is stated there. When neither is set, an enumeration of any length runs to its
    /// end. The step that would exceed a limit throws, and the enumeration fails with it. The
    /// entities returned before stay valid. The enumeration never ends as if it were
    /// complete: every further step fails with the same error.
    /// </para>
    /// </remarks>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.ReadLimitExceeded"/>: the step would have exceeded a read
    /// limit of the options, which <see cref="LatticeException.Limit"/> names.
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the child has begun to load the database again since
    /// the enumeration began, or the enumeration began during such a load, and the load took longer
    /// than <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/>.
    /// </exception>
    /// <exception cref="ObjectDisposedException">A step came after the database was closed.</exception>
    IEnumerable<TEntity> Enumerate();

    /// <summary>
    /// Creates a new entity and submits a new write. The primary key is taken from the entity.
    /// </summary>
    /// <param name="entity">The complete entity. Its version, if the entity type has one, is ignored and then written back.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels the write until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.DuplicateKey"/>: an entity with this key already exists.
    /// </exception>
    ValueTask<LatticeWriteResult> InsertAsync(TEntity entity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Repeats an insert whose outcome is unknown, under the ID of the original write.
    /// Otherwise as <see cref="InsertAsync(TEntity, CancellationToken)"/>.
    /// </summary>
    /// <param name="entity">The original entity. Its version is not part of the inputs.</param>
    /// <param name="repeatOf">The <see cref="LatticeWriteResult.OperationId"/> of the write being repeated.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels this attempt until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="ArgumentException">The ID is the default value; thrown by the call.</exception>
    /// <exception cref="LatticeException">
    /// As for <see cref="InsertAsync(TEntity, CancellationToken)"/>, and
    /// <see cref="LatticeErrorEnum.OperationConflict"/> for changed inputs,
    /// <see cref="LatticeErrorEnum.OperationExpired"/> for an expired ID,
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/> for an ID of another history, or
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the attempt of the ID that this repeat joined was
    /// withdrawn before dispatch by its own caller: nothing was executed, so repeat again with the ID.
    /// Another caller's token never cancels this repeat.
    /// </exception>
    ValueTask<LatticeWriteResult> InsertAsync(TEntity entity, LatticeOperationId repeatOf, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces an existing entity as a whole and submits a new write. Nothing of the previous
    /// state is merged into the new one. On an entity type with a version, the version of the
    /// entity must be the current one.
    /// </summary>
    /// <param name="entity">The complete new state of the entity.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels the write until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.NotFound"/>: no entity with this key exists, on an entity type
    /// without a version. <see cref="LatticeErrorEnum.RevisionConflict"/>: on an entity type with a
    /// version, the version is stale, unset or not assigned by the database, or no entity with
    /// this key exists.
    /// </exception>
    ValueTask<LatticeWriteResult> ReplaceAsync(TEntity entity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Repeats a replace whose outcome is unknown, under the ID of the original write.
    /// Otherwise as <see cref="ReplaceAsync(TEntity, CancellationToken)"/>.
    /// </summary>
    /// <param name="entity">The original entity, with the version it carried.</param>
    /// <param name="repeatOf">The <see cref="LatticeWriteResult.OperationId"/> of the write being repeated.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels this attempt until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="ArgumentException">The ID is the default value; thrown by the call.</exception>
    /// <exception cref="LatticeException">
    /// As for <see cref="ReplaceAsync(TEntity, CancellationToken)"/>, and
    /// <see cref="LatticeErrorEnum.OperationConflict"/> for changed inputs,
    /// <see cref="LatticeErrorEnum.OperationExpired"/> for an expired ID,
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/> for an ID of another history, or
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the attempt of the ID that this repeat joined was
    /// withdrawn before dispatch by its own caller: nothing was executed, so repeat again with the ID.
    /// Another caller's token never cancels this repeat.
    /// </exception>
    ValueTask<LatticeWriteResult> ReplaceAsync(TEntity entity, LatticeOperationId repeatOf, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the entity when its key is absent, otherwise replaces the existing entity
    /// as a whole, and submits a new write. It checks no version.
    /// </summary>
    /// <param name="entity">The complete entity. Its version, if the entity type has one, is ignored and then written back.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels the write until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    ValueTask<LatticeWriteResult> UpsertAsync(TEntity entity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Repeats an upsert whose outcome is unknown, under the ID of the original write.
    /// Otherwise as <see cref="UpsertAsync(TEntity, CancellationToken)"/>.
    /// </summary>
    /// <param name="entity">The original entity. Its version is not part of the inputs.</param>
    /// <param name="repeatOf">The <see cref="LatticeWriteResult.OperationId"/> of the write being repeated.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels this attempt until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="ArgumentException">The ID is the default value; thrown by the call.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.OperationConflict"/> for changed inputs,
    /// <see cref="LatticeErrorEnum.OperationExpired"/> for an expired ID,
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/> for an ID of another history, or
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the attempt of the ID that this repeat joined was
    /// withdrawn before dispatch by its own caller: nothing was executed, so repeat again with the ID.
    /// Another caller's token never cancels this repeat.
    /// </exception>
    ValueTask<LatticeWriteResult> UpsertAsync(TEntity entity, LatticeOperationId repeatOf, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the given entity and submits a new write. On an entity type with a version, the
    /// version of the entity must be the current one; without a version the entity is deleted by
    /// its key, unconditionally, and an absent key is an ordinary result.
    /// </summary>
    /// <param name="entity">The entity to delete, as read. The database does not change it.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels the write until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <returns>
    /// A result whose <see cref="LatticeWriteResult.Changed"/> is <see langword="true"/>
    /// when an entity was deleted.
    /// </returns>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.RevisionConflict"/>: on an entity type with a version, the
    /// version is stale, unset or not assigned by the database, or no entity with this key exists;
    /// nothing is deleted.
    /// </exception>
    ValueTask<LatticeWriteResult> DeleteAsync(TEntity entity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Repeats a delete of an entity whose outcome is unknown, under the ID of the original
    /// write. Otherwise as <see cref="DeleteAsync(TEntity, CancellationToken)"/>.
    /// </summary>
    /// <param name="entity">The original entity, with the version it carried.</param>
    /// <param name="repeatOf">The <see cref="LatticeWriteResult.OperationId"/> of the write being repeated.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels this attempt until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="ArgumentException">The ID is the default value; thrown by the call.</exception>
    /// <exception cref="LatticeException">
    /// As for <see cref="DeleteAsync(TEntity, CancellationToken)"/>, and
    /// <see cref="LatticeErrorEnum.OperationConflict"/> for changed inputs,
    /// <see cref="LatticeErrorEnum.OperationExpired"/> for an expired ID,
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/> for an ID of another history, or
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the attempt of the ID that this repeat joined was
    /// withdrawn before dispatch by its own caller: nothing was executed, so repeat again with the ID.
    /// Another caller's token never cancels this repeat.
    /// </exception>
    ValueTask<LatticeWriteResult> DeleteAsync(TEntity entity, LatticeOperationId repeatOf, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the entity with the given primary key and submits a new write. It checks no
    /// version. An absent key is an ordinary result, not a failure.
    /// </summary>
    /// <typeparam name="TKey">The type of the key value.</typeparam>
    /// <param name="key">The primary key.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels the write until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <returns>
    /// A result whose <see cref="LatticeWriteResult.Changed"/> is <see langword="true"/>
    /// when an entity was deleted and <see langword="false"/> when the key was already absent.
    /// </returns>
    ValueTask<LatticeWriteResult> DeleteAsync<TKey>(TKey key, CancellationToken cancellationToken = default)
        where TKey : notnull;

    /// <summary>
    /// Repeats a delete by key whose outcome is unknown, under the ID of the original write.
    /// Otherwise as <see cref="DeleteAsync{TKey}(TKey, CancellationToken)"/>: a repeat of a delete
    /// that found the key absent never deletes an entity created under that key since.
    /// </summary>
    /// <typeparam name="TKey">The type of the key value.</typeparam>
    /// <param name="key">The original primary key.</param>
    /// <param name="repeatOf">The <see cref="LatticeWriteResult.OperationId"/> of the write being repeated.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels this attempt until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <returns>The original result.</returns>
    /// <exception cref="ArgumentException">The ID is the default value; thrown by the call.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.OperationConflict"/> for changed inputs,
    /// <see cref="LatticeErrorEnum.OperationExpired"/> for an expired ID,
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/> for an ID of another history, or
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the attempt of the ID that this repeat joined was
    /// withdrawn before dispatch by its own caller: nothing was executed, so repeat again with the ID.
    /// Another caller's token never cancels this repeat.
    /// </exception>
    ValueTask<LatticeWriteResult> DeleteAsync<TKey>(TKey key, LatticeOperationId repeatOf, CancellationToken cancellationToken = default)
        where TKey : notnull;
}
