using System.Diagnostics.CodeAnalysis;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access;

/// <summary>
/// The entities of one entity type by name. Supports owned reads, protected views, enumeration
/// and writes. Obtained from <see cref="ILatticeDatabase.Set(string)"/>.
/// </summary>
/// <remarks>
/// <para>
/// Every entity type of the schema is available this way, whether or not a .NET class is
/// declared for it. Owned records and writes follow the same rules as
/// <see cref="ILatticeSet{TEntity}"/>, including Durable admission, cancellation,
/// acknowledgment, versions and replay of the retained outcome on an explicit repeat.
/// Records are owned copies. Every read answers from what this node has now, and at once, except
/// while a child loads the database again, as <see cref="ILatticeSet{TEntity}"/> says; to read
/// what an earlier write left, wait for its position once with
/// <see cref="ILatticeDatabase.WaitForPositionAsync"/>. A child gives each write
/// <see cref="LatticeDatabaseOptions.SlowPeerTimeout"/> to obtain a validated reply.
/// Cancellation can withdraw it only until the sender takes it. If the answer is lost
/// and execution was possible, check <see cref="LatticeException.OperationId"/> with
/// <see cref="ILatticeDatabase.GetOperationStatusAsync"/>. Only a write given that ID as
/// <c>repeatOf</c> repeats an earlier request; every other write is a new one. After a confirmed
/// commit, failure to confirm local application gives
/// <see cref="LatticeErrorEnum.SynchronizationTimeout"/> with the committed position.
/// The message explains why the wait ended when known. Do not repeat that write. Keep the
/// record, its collections and its byte arrays unchanged until the call completes.
/// A record of another entity type is an <see cref="ArgumentException"/>.
/// </para>
/// <para>
/// On an entity type with a version (<see cref="LatticeEntityType.Version"/>) every read fills
/// the version field of the record with the revision of the state it read, and a successful
/// insert, replace or upsert writes the new version into the record that was passed.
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
/// Writes to one entity are executed in the order their calls were made: a call that is made
/// after an earlier call has returned its task is executed after it, whether or not the earlier
/// task was awaited. Calls that race on different threads have no order between them. Writes
/// to different entities have no order beyond their positions.
/// </para>
/// </remarks>
public interface ILatticeSet
{
    /// <summary>The entity type this set serves.</summary>
    LatticeEntityType EntityType { get; }

    /// <summary>Starts a local partial update for the given key without reading the entity.</summary>
    /// <typeparam name="TKey">The type of the key supplied by the caller.</typeparam>
    /// <param name="key">The primary key, bound by the same rules as a read of this set.</param>
    /// <returns>An empty update of this entity type and database instance.</returns>
    /// <exception cref="ArgumentException">The key has an incompatible type or value.</exception>
    /// <exception cref="ObjectDisposedException">The database is closed.</exception>
    /// <exception cref="LatticeException"><see cref="LatticeErrorEnum.Unavailable"/> when the database is faulted.</exception>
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
    ILatticeIndex<LatticeRecord> Index(string indexName);

    /// <summary>Reads the entity with the given primary key from what this node has now.</summary>
    /// <typeparam name="TKey">The type of the key value.</typeparam>
    /// <param name="key">The primary key.</param>
    /// <returns>
    /// An owned copy of the entity; <see langword="null"/> when no entity has this key.
    /// </returns>
    LatticeRecord? Get<TKey>(TKey key)
        where TKey : notnull;

    /// <summary>Reads the entity with the given primary key from what this node has now.</summary>
    /// <typeparam name="TKey">The type of the key value.</typeparam>
    /// <param name="key">The primary key.</param>
    /// <param name="record">An owned copy of the entity, when found.</param>
    /// <returns><see langword="true"/> when the entity exists.</returns>
    bool TryGet<TKey>(TKey key, [MaybeNullWhen(false)] out LatticeRecord record)
        where TKey : notnull;

    /// <summary>
    /// Reads the entity with the given primary key, together with its revision, from what
    /// this node has now.
    /// </summary>
    /// <remarks>
    /// The revision is what a partial update takes as its expected revision. On an entity type
    /// with a version it is the revision the version of the returned record shows.
    /// </remarks>
    /// <typeparam name="TKey">The type of the key value.</typeparam>
    /// <param name="key">The primary key.</param>
    /// <param name="record">An owned copy of the entity, when found.</param>
    /// <param name="revision">The revision of exactly the returned state, when found.</param>
    /// <returns><see langword="true"/> when the entity exists.</returns>
    bool TryGet<TKey>(TKey key, [MaybeNullWhen(false)] out LatticeRecord record, out LatticeRevision revision)
        where TKey : notnull;

    /// <summary>
    /// Runs a short synchronous viewer over one state of the entity in place, when the entity exists.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The viewer and everything it borrows are valid only during the call. The viewer must
    /// return promptly, without performing I/O, waiting or calling the database. The entity
    /// can be replaced during the call, while the viewer keeps reading the state it started with.
    /// On an entity type with a version, the version field of the view shows the revision of
    /// that state.
    /// </para>
    /// <para>
    /// An open viewer holds back reclamation of all memory replaced since it began. Exhausting
    /// the memory budget can make writes and a child's application of them wait. Closing also
    /// waits for active viewers, and new reads wait if all protection slots are occupied. A child that
    /// has to load the database again waits for them too, however long they take, and serves nothing
    /// meanwhile (<see cref="LatticeStatusReasonEnum.ViewCallback"/>).
    /// </para>
    /// </remarks>
    /// <typeparam name="TKey">The type of primary key supplied.</typeparam>
    /// <typeparam name="TResult">The type of result, independent of the view's lifetime.</typeparam>
    /// <param name="key">The primary key, bound by the same rules as an owned read.</param>
    /// <param name="viewer">Called once with the protected view when the entity exists.</param>
    /// <param name="result">The viewer's result on a hit, or its type's default on a miss.</param>
    /// <returns>Whether the entity exists. The viewer is skipped when the key is absent.</returns>
    /// <exception cref="ArgumentException">The key has an incompatible type or value.</exception>
    /// <exception cref="ArgumentNullException">The key or viewer is null.</exception>
    /// <exception cref="ObjectDisposedException">The database is closed.</exception>
    /// <exception cref="LatticeException"><see cref="LatticeErrorEnum.Unavailable"/> when the database is unavailable.</exception>
    bool TryView<TKey, TResult>(TKey key, LatticeViewFunc<LatticeRecordView, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TKey : notnull;

    /// <summary>
    /// Runs a short synchronous viewer with caller-supplied state over the entity in place.
    /// The lifetime and failure rules of <see cref="TryView{TKey, TResult}"/> apply.
    /// </summary>
    /// <typeparam name="TKey">The type of primary key supplied.</typeparam>
    /// <typeparam name="TState">The type of state supplied to the viewer.</typeparam>
    /// <typeparam name="TResult">The type of result, independent of the view's lifetime.</typeparam>
    /// <param name="key">The primary key, bound by the same rules as an owned read.</param>
    /// <param name="state">State supplied unchanged to the viewer.</param>
    /// <param name="viewer">Called once with the protected view and state when the entity exists.</param>
    /// <param name="result">The viewer's result on a hit, or its type's default on a miss.</param>
    /// <returns>Whether the entity exists. The viewer is skipped when the key is absent.</returns>
    /// <exception cref="ArgumentException">The key has an incompatible type or value.</exception>
    /// <exception cref="ArgumentNullException">The key or viewer is null.</exception>
    /// <exception cref="ObjectDisposedException">The database is closed.</exception>
    /// <exception cref="LatticeException"><see cref="LatticeErrorEnum.Unavailable"/> when the database is unavailable.</exception>
    bool TryView<TKey, TState, TResult>(TKey key, TState state, LatticeViewFunc<LatticeRecordView, TState, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TKey : notnull;

    /// <summary>
    /// Enumerates owned copies of all entities of the entity type from what this node has
    /// now, in no particular order, within the read limits of the database options. The
    /// traversal and the limits follow the rules of <see cref="ILatticeSet{TEntity}.Enumerate"/>.
    /// </summary>
    /// <remarks>
    /// The engine remembers the keys it has returned for the length of the pass, so that none
    /// is returned twice; that memory grows with the pass and is what a memory limit of a read
    /// bounds.
    /// </remarks>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.ReadLimitExceeded"/>: the step would have exceeded a read
    /// limit of the options, which <see cref="LatticeException.Limit"/> names.
    /// </exception>
    /// <exception cref="ObjectDisposedException">A step came after the database was closed.</exception>
    IEnumerable<LatticeRecord> Enumerate();

    /// <summary>
    /// Creates a new entity and submits a new write. The primary key is taken from the record.
    /// </summary>
    /// <param name="record">The complete entity. Its version, if the entity type has one, is ignored and then written back.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels the write until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.DuplicateKey"/>: an entity with this key already exists.
    /// </exception>
    ValueTask<LatticeWriteResult> InsertAsync(LatticeRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Repeats an insert whose outcome is unknown, under the ID of the original write.
    /// Otherwise as <see cref="InsertAsync(LatticeRecord, CancellationToken)"/>.
    /// </summary>
    /// <param name="record">The original record. Its version is not part of the inputs.</param>
    /// <param name="repeatOf">The <see cref="LatticeWriteResult.OperationId"/> of the write being repeated.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels this attempt until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="ArgumentException">The ID is the default value; thrown by the call.</exception>
    /// <exception cref="LatticeException">
    /// As for <see cref="InsertAsync(LatticeRecord, CancellationToken)"/>, and
    /// <see cref="LatticeErrorEnum.OperationConflict"/> for changed inputs,
    /// <see cref="LatticeErrorEnum.OperationExpired"/> for an expired ID,
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/> for an ID of another history, or
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the attempt of the ID that this repeat joined was
    /// withdrawn before dispatch by its own caller: nothing was executed, so repeat again with the ID.
    /// Another caller's token never cancels this repeat.
    /// </exception>
    ValueTask<LatticeWriteResult> InsertAsync(LatticeRecord record, LatticeOperationId repeatOf, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces an existing entity as a whole and submits a new write. On an entity type with a
    /// version, the version of the record must be the current one.
    /// </summary>
    /// <param name="record">The complete new state of the entity.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels the write until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.NotFound"/>: no entity with this key exists, on an entity type
    /// without a version. <see cref="LatticeErrorEnum.RevisionConflict"/>: on an entity type with a
    /// version, the version is stale, unset or not assigned by the database, or no entity with
    /// this key exists.
    /// </exception>
    ValueTask<LatticeWriteResult> ReplaceAsync(LatticeRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Repeats a replace whose outcome is unknown, under the ID of the original write.
    /// Otherwise as <see cref="ReplaceAsync(LatticeRecord, CancellationToken)"/>.
    /// </summary>
    /// <param name="record">The original record, with the version it carried.</param>
    /// <param name="repeatOf">The <see cref="LatticeWriteResult.OperationId"/> of the write being repeated.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels this attempt until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="ArgumentException">The ID is the default value; thrown by the call.</exception>
    /// <exception cref="LatticeException">
    /// As for <see cref="ReplaceAsync(LatticeRecord, CancellationToken)"/>, and
    /// <see cref="LatticeErrorEnum.OperationConflict"/> for changed inputs,
    /// <see cref="LatticeErrorEnum.OperationExpired"/> for an expired ID,
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/> for an ID of another history, or
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the attempt of the ID that this repeat joined was
    /// withdrawn before dispatch by its own caller: nothing was executed, so repeat again with the ID.
    /// Another caller's token never cancels this repeat.
    /// </exception>
    ValueTask<LatticeWriteResult> ReplaceAsync(LatticeRecord record, LatticeOperationId repeatOf, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the entity when its key is absent, otherwise replaces the existing entity
    /// as a whole, and submits a new write. It checks no version.
    /// </summary>
    /// <param name="record">The complete entity. Its version, if the entity type has one, is ignored and then written back.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels the write until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    ValueTask<LatticeWriteResult> UpsertAsync(LatticeRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Repeats an upsert whose outcome is unknown, under the ID of the original write.
    /// Otherwise as <see cref="UpsertAsync(LatticeRecord, CancellationToken)"/>.
    /// </summary>
    /// <param name="record">The original record. Its version is not part of the inputs.</param>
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
    ValueTask<LatticeWriteResult> UpsertAsync(LatticeRecord record, LatticeOperationId repeatOf, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the entity of the given record and submits a new write. On an entity type with a
    /// version, the version of the record must be the current one; without a version the entity
    /// is deleted by its key, unconditionally, and an absent key is an ordinary result.
    /// </summary>
    /// <param name="record">The entity to delete, as read. The database does not change it.</param>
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
    ValueTask<LatticeWriteResult> DeleteAsync(LatticeRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Repeats a delete of a record whose outcome is unknown, under the ID of the original
    /// write. Otherwise as <see cref="DeleteAsync(LatticeRecord, CancellationToken)"/>.
    /// </summary>
    /// <param name="record">The original record, with the version it carried.</param>
    /// <param name="repeatOf">The <see cref="LatticeWriteResult.OperationId"/> of the write being repeated.</param>
    /// <param name="cancellationToken">
    /// On a child, cancels this attempt until the sender takes it. On a master, cancels it until dispatch.
    /// </param>
    /// <exception cref="ArgumentException">The ID is the default value; thrown by the call.</exception>
    /// <exception cref="LatticeException">
    /// As for <see cref="DeleteAsync(LatticeRecord, CancellationToken)"/>, and
    /// <see cref="LatticeErrorEnum.OperationConflict"/> for changed inputs,
    /// <see cref="LatticeErrorEnum.OperationExpired"/> for an expired ID,
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/> for an ID of another history, or
    /// <see cref="LatticeErrorEnum.Unavailable"/> when the attempt of the ID that this repeat joined was
    /// withdrawn before dispatch by its own caller: nothing was executed, so repeat again with the ID.
    /// Another caller's token never cancels this repeat.
    /// </exception>
    ValueTask<LatticeWriteResult> DeleteAsync(LatticeRecord record, LatticeOperationId repeatOf, CancellationToken cancellationToken = default);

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
