using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice;

/// <summary>
/// One database instance: its schema and entities. Create and open it with
/// <c>LatticeDatabase</c>; close it with <see cref="CloseAsync"/> or <c>await using</c>.
/// </summary>
/// <remarks>
/// An instance is opened once and closed once. All members are safe to call from several
/// threads. To recover from <see cref="LatticeDatabaseStateEnum.Faulted"/> or to use the
/// database after closing, create a new instance.
/// </remarks>
public interface ILatticeDatabase : IAsyncDisposable, IDisposable
{
    /// <summary>The current lifecycle state.</summary>
    LatticeDatabaseStateEnum State { get; }

    /// <summary>
    /// Observes this instance locally, including during opening, on fault, while
    /// closing and after close. Each call returns an independent observation.
    /// </summary>
    /// <remarks>
    /// Does not contact another node or wait for readiness, writes, readers or
    /// application code. Counters may change while sampled. To require a position
    /// for the reads that follow, use <see cref="WaitForPositionAsync"/>.
    /// </remarks>
    LatticeDatabaseStatus GetLocalStatus();

    /// <summary>
    /// Looks up a write by ID alone. A connected child asks the master. An unavailable
    /// answer, including a lost reply, leaves the outcome <see cref="LatticeOperationStateEnum.Unknown"/>.
    /// </summary>
    /// <remarks>
    /// A child that has lost its master, or that loads the database again, answers
    /// <see cref="LatticeOperationStateEnum.Unknown"/> at once; ask again when it is connected and ready.
    /// A Durable master reports <see cref="LatticeOperationStateEnum.Unknown"/> until the
    /// group of the write commits; it never reports
    /// <see cref="LatticeOperationStateEnum.Pending"/>. For an inactive ID the master consults
    /// the provider. The wait, including queue time, is bounded by
    /// <see cref="LatticeDatabaseOptions.PersistenceAttemptTimeout"/>.
    /// A lookup that times out after the sender took it disconnects the child and returns
    /// <see cref="LatticeOperationStateEnum.Unknown"/>. See <see cref="LatticeDatabaseOptions.SlowPeerTimeout"/>.
    /// The lookup neither repeats the write nor waits for it to finish. A committed result
    /// does not prove local application. Wait for the committed position with
    /// <see cref="WaitForPositionAsync"/> before a dependent read. For an unresolved
    /// outcome, keep the same ID and inputs, and repeat the write with the ID as its
    /// <c>repeatOf</c>.
    /// </remarks>
    /// <param name="id">The ID assigned to the write.</param>
    /// <param name="cancellationToken">
    /// Ends your wait at once. A lookup the master has already sent to its store finishes there
    /// within its own deadline.
    /// </param>
    /// <exception cref="ArgumentException">The ID is invalid. Thrown by the call.</exception>
    /// <exception cref="LatticeException">
    /// The returned task reports <see cref="LatticeErrorEnum.HistoryMismatch"/> for an ID
    /// from another history or <see cref="LatticeErrorEnum.Unavailable"/> when the open has not
    /// completed or the instance is faulted.
    /// </exception>
    /// <exception cref="OperationCanceledException">The lookup was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The returned task reports a closed instance.</exception>
    ValueTask<LatticeOperationStatus> GetOperationStatusAsync(LatticeOperationId id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The schema of the database. A child has the schema its master had when the child was opened, for
    /// as long as it is open. The property answers also while a child loads the database again.
    /// </summary>
    /// <remarks>
    /// When the master is opened again with another schema, the child does not take it and reports
    /// <see cref="LatticeStatusReasonEnum.SchemaChanged"/>.
    /// </remarks>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the open has not completed, or the database is
    /// faulted.
    /// </exception>
    LatticeSchema Schema { get; }

    /// <summary>
    /// The position this instance has reached: on a master the last write it has published,
    /// on a child the last write it has applied.
    /// </summary>
    /// <remarks>
    /// It never goes back on one instance, except on a child that loaded the database again from a
    /// master that no longer has the last writes: an in-memory master that was opened again, or one
    /// whose store lost them in a failover. The history or the leadership of the position is then
    /// another one.
    /// </remarks>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the database is not ready, also while a child loads
    /// it again. The property does not wait.
    /// </exception>
    LatticePosition Position { get; }

    /// <summary>
    /// Named advisory locks shared by all nodes of this database. Every participant
    /// must use the same name. Entity operations do not acquire or check these locks.
    /// </summary>
    ILatticeLocks Locks { get; }

    /// <summary>
    /// The address at which this master accepts its children, with the port it actually listens
    /// at: when <see cref="LatticeDatabaseOptions.ListenUri"/> names port 0, the port the system
    /// chose. <see langword="null"/> for a master opened without
    /// <see cref="LatticeDatabaseOptions.ListenUri"/> and for a child.
    /// </summary>
    /// <remarks>
    /// It is the host of <see cref="LatticeDatabaseOptions.ListenUri"/> as it was given, with the port
    /// the master listens at. A child of this master is given this address as
    /// <see cref="LatticeDatabaseOptions.MasterUri"/>. The hosts <c>0.0.0.0</c> and <c>[::]</c> name no
    /// machine: a child is then given the name or an address of the master's machine, with this
    /// port. It does not change after the open.
    /// </remarks>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the database is not ready.
    /// </exception>
    Uri? ListenUri { get; }

    /// <summary>
    /// Waits until this instance has applied the given position: all writes up to it, with
    /// their index changes, are then readable here.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An application carries one position between related requests: the
    /// <see cref="Access.LatticeWriteResult.Position"/> of its last write. It waits for it once
    /// per request on the node that serves the request, then reads and writes as usual; no read
    /// or write takes a position. If the instance is already there, the call completes at once. It does not
    /// contact the master, does not wait for other nodes and does not follow newer writes:
    /// the target is the position given.
    /// </para>
    /// <para>
    /// Success is a lower bound, not a snapshot: later writes may already be visible, and
    /// nothing is locked. Once the wait has succeeded, the reads that follow on this
    /// instance see that position or a later one, also when a child loads the database again
    /// in between. There is one exception: the write itself is gone, because an in-memory master was
    /// opened again or a failover of the store lost it. A later read then answers from the database as
    /// it is now, without that write and without an error, since a read names no position. Wait for the
    /// position again to find out: that ends in <see cref="LatticeErrorEnum.HistoryMismatch"/>, or after
    /// a failover possibly in <see cref="LatticeErrorEnum.SynchronizationTimeout"/> (below).
    /// </para>
    /// <para>
    /// A child that loses its master connects again by itself and, when it was away for too long,
    /// loads the database again. A wait goes on meanwhile: it succeeds when the child is ready and
    /// has reached the position in time. When the child comes back to a master of another history, or
    /// to one whose store lost the write of the position in a failover, the wait ends in
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/>. After a failover it ends in
    /// <see cref="LatticeErrorEnum.SynchronizationTimeout"/> instead when the store kept nothing of what
    /// the master of that write wrote: the child then cannot tell a lost write from one it has yet to
    /// receive. Wait for the position on the master, which answers at once.
    /// </para>
    /// <para>
    /// A wait in flight when the instance is closed ends in <see cref="LatticeErrorEnum.Unavailable"/>.
    /// </para>
    /// </remarks>
    /// <param name="position">The position to wait for.</param>
    /// <param name="timeout">
    /// How long to wait; <see langword="null"/> for
    /// <see cref="LatticeDatabaseOptions.SynchronizationTimeout"/>. Always finite.
    /// </param>
    /// <param name="cancellationToken">Cancels the wait, nothing else.</param>
    /// <exception cref="ArgumentException">The position is the default value; thrown by the call.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The timeout is not finite and positive; thrown by the call.
    /// </exception>
    /// <exception cref="LatticeException">
    /// Through the returned task, also when no wait is needed:
    /// <see cref="LatticeErrorEnum.SynchronizationTimeout"/>: the instance did not reach the
    /// position in time.
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/>: the position belongs to another
    /// database history, or a failover of the store lost its write.
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the open has not completed, or the database is
    /// faulted or was closed during the wait.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// The database was closed; through the returned task.
    /// </exception>
    ValueTask WaitForPositionAsync(LatticePosition position, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the database and completes when it is <see cref="LatticeDatabaseStateEnum.Ready"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A MemoryOnly master starts with the configured schema. A Durable master acquires
    /// exclusive leadership and creates a new store with the configured schema or reopens
    /// the saved catalog. On reopen omit the schema or supply an exact match, including
    /// names and version. An exact match keeps the supplied schema's record and field
    /// handles valid. A new master starts at position zero. A reopened master loads
    /// its saved base, replays the committed journal after it and rebuilds indexes before
    /// accepting children or serving reads. Recovery shares the original <see cref="LatticeDatabaseOptions.OpenTimeout"/>.
    /// </para>
    /// <para>
    /// With
    /// <see cref="LatticeDatabaseOptions.ListenUri"/> it also accepts children at that address,
    /// and <see cref="ListenUri"/> reports the port it listens at. A host name there is looked up
    /// while the call waits, within <see cref="LatticeDatabaseOptions.OpenTimeout"/>. Without a name
    /// to look up, a MemoryOnly master is open when the call returns.
    /// </para>
    /// <para>
    /// A child connects to the master at <see cref="LatticeDatabaseOptions.MasterUri"/>, loads
    /// the whole database and only then becomes readable. The call fails with
    /// <see cref="LatticeErrorEnum.Unavailable"/> and closes the instance if the master cannot be
    /// reached, nothing arrives for <see cref="LatticeDatabaseOptions.OpenTimeout"/>, or the
    /// initial state exceeds the child's memory budget or addressable root slots. If the child could
    /// not reach its master, the inner exception is the last failure of an attempt, when there was one.
    /// Once ready, a child under capacity pressure keeps its local reads and applied position.
    /// While its connection remains usable, it resumes applying in order when it can hold
    /// the first blocked change. A child that loses its master comes back by itself, and loads the
    /// database again when it has to (<see cref="LatticeStatusReasonEnum.ReloadRequired"/>). You open a
    /// new one only when the master has another schema
    /// (<see cref="LatticeStatusReasonEnum.SchemaChanged"/>), when the options or the version of the
    /// child have to change (<see cref="LatticeStatusReasonEnum.MasterRefused"/>), or when the child is
    /// <see cref="LatticeDatabaseStateEnum.Faulted"/>, for example because its memory did not hold the
    /// database (<see cref="LatticeStatusReasonEnum.Memory"/>).
    /// </para>
    /// <para>
    /// Background maintenance, the listener and replication workers run without the execution
    /// context of the caller that opens the database.
    /// </para>
    /// <para>
    /// A master and its children can be opened in one process. Cancelling or failing the
    /// call closes the instance; a cancelled call ends in <see cref="OperationCanceledException"/>.
    /// If the instance is closed while the open waits, the open ends in
    /// <see cref="OperationCanceledException"/> as well, not in
    /// <see cref="LatticeErrorEnum.Unavailable"/> as other operations in flight do: the caller has
    /// no instance yet that could be unavailable, and closing it withdraws the request to open.
    /// An open called on a closed instance is <see cref="ObjectDisposedException"/>. An open that
    /// fails, times out or is cancelled releases the instance's resources. Only the end of the
    /// provider's connection may come after cancellation or expiry. The connection executes no
    /// work for the instance any more. Until the store has noticed its end, an open that follows
    /// can report <see cref="LatticeErrorEnum.Unavailable"/>: try it again. The provider's
    /// documentation says for how long.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">
    /// Cancels opening. Every wait of the open honors it, a child's attempts to reach its master
    /// and its waits for the data of the load included.
    /// </param>
    /// <exception cref="InvalidOperationException">The database has already been opened.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/> if a new store needs a schema
    /// or a master could not listen at its
    /// <see cref="LatticeDatabaseOptions.ListenUri"/>, because the address is already in use for
    /// example; the message names the address and gives the reason the system reports, and the
    /// instance is closed. The
    /// same code if a child's master, or the store of a Durable master, has another
    /// <see cref="LatticeDatabaseOptions.DatabaseName"/>; the message names both names, and the
    /// instance is closed.
    /// <see cref="LatticeErrorEnum.InvalidSchema"/> if the supplied schema has an
    /// unsupported layout or differs from the saved one. The stored schema is never
    /// replaced by opening.
    /// <see cref="LatticeErrorEnum.Unavailable"/> if a Durable master cannot acquire
    /// leadership, the store is damaged or unreachable or did not confirm the open, as while a
    /// synchronous standby is away, the saved layout cannot be
    /// loaded within the instance's memory budget or the total
    /// <see cref="LatticeDatabaseOptions.OpenTimeout"/> expires. An occupied store is
    /// refused immediately. Cleanup uses the remaining time and preserves the original
    /// failure. The same code applies if the host name of a master's
    /// <see cref="LatticeDatabaseOptions.ListenUri"/> was not resolved within that time, or if a
    /// child could not reach its master, or received
    /// nothing from it, for <see cref="LatticeDatabaseOptions.OpenTimeout"/>, or a failure that
    /// another attempt cannot mend ended its open at once, as
    /// <see cref="LatticeDatabaseOptions.OpenTimeout"/> says; the message names the reason, and the
    /// instance is closed. A master with another <see cref="LatticeDatabaseOptions.DatabaseName"/>
    /// ends a child's open at once as well, with <see cref="LatticeErrorEnum.InvalidConfiguration"/>,
    /// and so does a Durable store created under another name.
    /// </exception>
    /// <exception cref="OperationCanceledException">Opening was cancelled or the instance was closed while waiting.</exception>
    ValueTask OpenAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the entities of the entity type that the schema declares for the .NET class
    /// <typeparamref name="TEntity"/>. The entity type, its key and its fields are taken
    /// from the schema; the returned object is cached and safe to share between threads.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Keep the object for as long as the instance is open. It stays usable, with the indexes taken
    /// from it, when a child loads the database again, and the call answers during such a load too;
    /// the reads of the set then wait as <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/> says.
    /// </para>
    /// <para>
    /// The class is bound to its entity type here, once: every field of the entity type is
    /// matched with a property of the class, and the class is not checked again when an
    /// entity is read or written. The property of a field is the one C# finds by the name of
    /// the field on the class: the public member of that name of the most derived class that
    /// declares one. It has to be an instance property of the type the field needs.
    /// A property that hides one of its base class with that type binds, and the field is
    /// read from and written to it.
    /// </para>
    /// <para>
    /// The schema is the only source of stored fields, and a whole-object write never drops a
    /// value quietly. A public property with a set accessor, <c>set</c> or <c>init</c> of any
    /// accessibility, and no field of its name is therefore refused, unless it is marked
    /// <see cref="LatticeNotStoredAttribute"/>: add the field to the schema, or mark the property.
    /// The database never reads or writes a marked property, and an object a read returns has the
    /// value its constructor gives it there. A get-only property needs no mark and is skipped. A
    /// mark on the property of a field is refused. The marks are read once, here.
    /// </para>
    /// <para>
    /// The property of a field has a public get accessor and a set accessor of any
    /// accessibility: public, <c>internal</c>, <c>protected</c>, <c>private</c> or
    /// <c>init</c>. The database sets the value through that accessor when it builds an
    /// object, so a class may keep its properties closed for writing by the application. The
    /// accessors are those C# sees for the property on the class, inherited ones included: a
    /// class that overrides only the get accessor of a virtual property is set through the
    /// accessor of its base class. When the public member C# finds on the class by the name of
    /// a field is not a property — a public field that hides a property of a base class — the
    /// class is refused: the hidden property is not bound in its place.
    /// </para>
    /// <para>
    /// The type a field needs follows from its declaration, by one rule for every position: a
    /// property, and an element, a key or a value of a collection alike.
    /// </para>
    /// <list type="table">
    /// <listheader>
    /// <term>Declared</term>
    /// <description>In a bound class</description>
    /// </listheader>
    /// <item>
    /// <term>A scalar or <see cref="LatticeFieldTypeEnum.Binary"/></term>
    /// <description>Its <see cref="LatticeValueDeclaration.ValueType"/>.</description>
    /// </item>
    /// <item>
    /// <term><see cref="LatticeFieldTypeEnum.Enum"/></term>
    /// <description>The underlying integer type, or a .NET enum that agrees with the enum type.</description>
    /// </item>
    /// <item>
    /// <term><see cref="LatticeFieldTypeEnum.Owned"/></term>
    /// <description>The class named by <see cref="LatticeOwnedType.ClrTypeName"/> of the owned type.</description>
    /// </item>
    /// <item>
    /// <term><see cref="LatticeFieldTypeEnum.Reference"/></term>
    /// <description>The scalar key type of the target or <see cref="PrimaryKey"/> for
    /// several fields. Use <c>PrimaryKey?</c> for a nullable composite reference.</description>
    /// </item>
    /// <item>
    /// <term><see cref="LatticeFieldTypeEnum.List"/> of T</term>
    /// <description><c>List&lt;T&gt;</c> or <c>T[]</c>.</description>
    /// </item>
    /// <item>
    /// <term><see cref="LatticeFieldTypeEnum.Map"/> of K, V</term>
    /// <description><c>Dictionary&lt;K, V&gt;</c>.</description>
    /// </item>
    /// <item>
    /// <term><see cref="LatticeFieldTypeEnum.Set"/> of T</term>
    /// <description><c>HashSet&lt;T&gt;</c>.</description>
    /// </item>
    /// </list>
    /// <para>
    /// T, K and V are found by the same table, and a nullable position whose type is a value
    /// type is <see cref="Nullable{T}"/> of that type. A List of owned values is therefore a
    /// <c>List&lt;T&gt;</c> or an array of the class of the owned type, and a Map of them a
    /// <c>Dictionary</c> with that class as its value.
    /// </para>
    /// <para>
    /// An Enum declared as its underlying integer holds the value as it is stored, and binding
    /// does not compare it with the members of the enum type; a write checks the value, as it
    /// checks the value of a .NET enum, by <see cref="LatticeEnumType.IsValid"/>. A .NET enum,
    /// as a property or at a position inside a collection, has to agree with the enum type: the
    /// same underlying type, the same members, every name with its value in both directions, and
    /// <see cref="FlagsAttribute"/> exactly when the enum type is a Flags type. A .NET enum
    /// with two names for one value therefore agrees only with an enum type that declares both
    /// names. Nothing is mapped or guessed.
    /// </para>
    /// <para>
    /// The class of an owned type is bound as the class of an entity type is: it is not
    /// abstract and has a public parameterless constructor, it has for every field of the
    /// owned type a property found and set by the same rules, and its own owned values and
    /// collections follow the table. An owned type that names no <c>ClrType</c> has no form
    /// in a class, and neither has <see cref="LatticeOwnedValue"/>, which only a record holds.
    /// </para>
    /// <para>
    /// A class that does not agree with the schema is found here, and not later when a value
    /// is read or written. Every way it can fail is <see cref="LatticeErrorEnum.BindingFailed"/>;
    /// none ends in another exception. The members of <see cref="ILatticeWriteBatch"/> that
    /// take an entity class bind it in the same way.
    /// </para>
    /// </remarks>
    /// <typeparam name="TEntity">A .NET class named by a <c>ClrType</c> in the schema.</typeparam>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.BindingFailed"/>: the schema declares no entity type for
    /// the class; the class, or the class of an owned type it holds, is abstract or has no
    /// public parameterless constructor; the member that C# finds by the name of a field, in
    /// the class or in the class of an owned type, is missing or is not a property, such as a
    /// public field that hides a property of a base class; that property is static, an
    /// indexer, without a public get accessor or without a set accessor, or of another type
    /// than the table gives, a .NET enum that does not agree with its enum type included; a
    /// field at any position is of an owned type that names no <c>ClrType</c>; or a property,
    /// an element or a value is a <see cref="LatticeOwnedValue"/>; a public property with a set
    /// accessor has no field and no <see cref="LatticeNotStoredAttribute"/>, or the property of a
    /// field has that mark, in the class or in the class of an owned type. The message names the
    /// class and, where one is concerned, the property or the member that stands in its
    /// place, every property without a field among them; for a field of an owned type that names
    /// no <c>ClrType</c> and for a <see cref="LatticeOwnedValue"/> it names the owned type as well.
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the open has not completed, or the database is
    /// faulted.
    /// </exception>
    ILatticeSet<TEntity> Set<TEntity>()
        where TEntity : class;

    /// <summary>
    /// Returns the entities of an entity type by its name, as records. Works for every
    /// entity type of the schema and needs no .NET class. The object stays usable as the one of
    /// <see cref="Set{TEntity}"/> does.
    /// </summary>
    /// <param name="entityName">The entity type name declared in the schema.</param>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.BindingFailed"/>: the schema has no such entity type.
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the open has not completed, or the database is
    /// faulted.
    /// </exception>
    ILatticeSet Set(string entityName);

    /// <summary>
    /// Starts a batch of writes that succeed or fail together. We recommend
    /// <c>using var batch = database.CreateWriteBatch();</c> so an early return or an
    /// exception releases the local memory reservation for an unsubmitted batch.
    /// </summary>
    /// <remarks>
    /// Adding an operation reserves memory on this instance without contacting the master.
    /// Disposal never submits or cancels a write. Always await the commit and check its
    /// outcome. See <see cref="ILatticeWriteBatch"/>. A child that loads the database again still
    /// prepares batches, and one prepared before or during that load can be committed after it.
    /// </remarks>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/>: the open has not completed, or the database is
    /// faulted.
    /// </exception>
    ILatticeWriteBatch CreateWriteBatch();

    /// <summary>
    /// Closes the database, lets started writes reach their outcome and releases its native memory.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Entities returned by earlier reads stay valid. A MemoryOnly database saves nothing:
    /// its data is gone after closing. A child whose master has closed keeps serving its
    /// local reads.
    /// </para>
    /// <para>
    /// By the time <see cref="State"/> reports <see cref="LatticeDatabaseStateEnum.Closed"/>,
    /// the instance has stopped admitting new reads and writes. A read that races the close
    /// returns the whole entity or throws <see cref="ObjectDisposedException"/>, and the close
    /// waits for the reads in progress to end.
    /// </para>
    /// <para>
    /// After the close a read throws <see cref="ObjectDisposedException"/>, also through a set or
    /// an index obtained earlier, and so does every step of an enumeration or a search, one begun
    /// before the close included: a pass never ends as if it had returned everything. So do
    /// <see cref="Set{TEntity}"/>, <see cref="Set(string)"/>, <see cref="CreateWriteBatch"/>,
    /// starting an update and adding to a batch. A further close or dispose completes as the first
    /// one did; every other uncancelled asynchronous call with valid arguments reports
    /// <see cref="ObjectDisposedException"/> through its returned task, also a write through a
    /// set obtained earlier and the submission of an update or a batch prepared earlier.
    /// <see cref="State"/> and <see cref="GetLocalStatus"/> still answer.
    /// </para>
    /// <para>
    /// A wait for a position interrupted by close ends in <see cref="LatticeErrorEnum.Unavailable"/>.
    /// A write the master has started reaches its outcome. A pending
    /// <see cref="OpenAsync"/> is cancelled.
    /// </para>
    /// <para>
    /// A child closes without waiting for its master. A confirmed refusal stands. A
    /// known commit whose application the child could not confirm gives
    /// <see cref="LatticeErrorEnum.SynchronizationTimeout"/> with the committed position
    /// and the reason the wait ended. Do not repeat the write.
    /// Otherwise, if the whole request could have reached the master, the call reports
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/> even if the send never completed.
    /// If the child knows the write could not execute, for example because it was still
    /// queued, it reports <see cref="LatticeErrorEnum.Unavailable"/>.
    /// </para>
    /// <para>
    /// A master also stops accepting children and ends every connection to them, and its close
    /// completes only once no work of the instance runs any more and its port is free: another
    /// instance can listen at the address as soon as the close has completed.
    /// </para>
    /// <para>
    /// A Durable master saves, once its writes have ended, the entities that changed since its
    /// last checkpoint into the saved base, so that the next open replays no journal. This
    /// costs the close the time of writing those entities to the store, at full speed and
    /// without the pauses of the background checkpoint: the rest of a checkpoint the close finds
    /// running, then what changed after it. After ordinary writes that is what
    /// <see cref="LatticeDatabaseOptions.CheckpointJournalBytes"/> of journal or
    /// <see cref="LatticeDatabaseOptions.CheckpointAge"/> of writes changed; after writes that
    /// outran the background checkpoint, more: the close, and a dispose, has no bound of its own and
    /// takes as long as saving that backlog takes. Each transaction is bounded by
    /// <see cref="LatticeDatabaseOptions.PersistenceAttemptTimeout"/>. A failure of that save
    /// is not reported by the close and loses nothing: the journal behind it stays, and the
    /// next open replays it. A process that ends before the save finished loses nothing either.
    /// </para>
    /// <para>
    /// A close or dispose shares the instance's close. Successful completion means the
    /// native memory has been released. A Durable master releases leadership once with
    /// a fresh <see cref="LatticeDatabaseOptions.OpenTimeout"/> budget. If the store does not answer, the
    /// close leaves the save out and ends within that budget and twice
    /// <see cref="LatticeDatabaseOptions.PersistenceAttemptTimeout"/>, counted from the call or from the
    /// moment the store fell silent if that was later. Children that do not answer can add one
    /// <see cref="LatticeDatabaseOptions.SlowPeerTimeout"/> for all of them together, since a Ready master
    /// ends their connections before it releases its leadership. A caller's cancellation token ends only that
    /// caller's wait, with <see cref="OperationCanceledException"/>, and the close goes on. The
    /// synchronous <see cref="IDisposable.Dispose"/> blocks its thread until the close has completed.
    /// </para>
    /// <para>
    /// If a Durable master cannot release its leadership, because the store ended the session shortly
    /// before, the connection was lost, or the store did not answer within
    /// <see cref="LatticeDatabaseOptions.OpenTimeout"/>, the close, a dispose included, throws
    /// <see cref="LatticeException"/> with <see cref="LatticeErrorEnum.Unavailable"/>. The instance is
    /// closed all the same, and every confirmed write is in the store. An open that follows reports
    /// <see cref="LatticeErrorEnum.Unavailable"/> until the store has noticed the end of the session:
    /// try it again.
    /// </para>
    /// <para>
    /// If automatic maintenance failed unexpectedly, close reports the original failure after cleanup, and
    /// <see cref="LatticeDatabaseStatus.MaintenanceFailure"/> retains its classification. If an unexpected
    /// failure ended the work that a Durable master does on its store in the background, such as its
    /// checkpoints, close reports that failure, and the status does not classify it.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">
    /// Cancels waiting for the close to finish. The database still closes.
    /// </param>
    ValueTask CloseAsync(CancellationToken cancellationToken = default);
}
