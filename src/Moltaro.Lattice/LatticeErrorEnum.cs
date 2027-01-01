namespace Moltaro.Lattice;

/// <summary>
/// Reason of a <see cref="LatticeException"/>.
/// </summary>
public enum LatticeErrorEnum
{
    /// <summary>The database options are missing a required value or combine incompatible ones.</summary>
    /// <remarks>
    /// An open is refused with it, at once, when the options name another database than the one it
    /// finds: a child whose master serves a database of another
    /// <see cref="LatticeDatabaseOptions.DatabaseName"/>, and a Durable master whose store was created
    /// under another name. The message names both names.
    /// </remarks>
    InvalidConfiguration = 1,

    /// <summary>The schema descriptor or the compiled schema is not valid.</summary>
    InvalidSchema = 10,

    /// <summary>
    /// The requested entity type does not exist in the schema, or the .NET class does not
    /// match its declaration by the rules that <see cref="ILatticeDatabase.Set{TEntity}"/>
    /// states.
    /// </summary>
    BindingFailed = 2,

    /// <summary>The submitted entity violates the schema. Nothing was written.</summary>
    /// <remarks>
    /// Text that is not well-formed — a surrogate without its pair — is refused in the same
    /// way, at any depth, and is never stored and never replaced by another character. A
    /// String or Binary value that is larger than one value may be, as
    /// <see cref="Schema.LatticeFieldTypeEnum.String"/> and
    /// <see cref="Schema.LatticeFieldTypeEnum.Binary"/> state, in a field of the entity, a field
    /// of an owned value or an element of a List, is refused in the same way; and so is a List, at
    /// any depth, of more elements than <see cref="Schema.LatticeFieldTypeEnum.List"/> states, for
    /// an entity type the engine stores. An
    /// integer outside its enum type’s range or rejected by a closed enum is refused too.
    /// </remarks>
    ValidationFailed = 3,

    /// <summary>Insert found an existing entity with the same primary key. Nothing was written.</summary>
    DuplicateKey = 4,

    /// <summary>A replacement or partial update found no entity with the given primary key. Nothing was written.</summary>
    NotFound = 5,

    /// <summary>
    /// The entity changed or disappeared since the expected revision was read. Nothing was
    /// written; the application decides whether to read again and resubmit.
    /// </summary>
    RevisionConflict = 6,

    /// <summary>
    /// The write was refused before commit because the instance cannot hold it. It has no
    /// effect and will never run later. <see cref="LatticeException.Limit"/> names the exhausted
    /// resource, such as <see cref="LatticeLimitEnum.Memory"/> for the instance memory budget
    /// or <see cref="LatticeLimitEnum.RootSlots"/> for the addresses of entity lifetimes.
    /// </summary>
    WriteRejected = 7,

    /// <summary>
    /// The outcome of the write is unknown: it may or may not have been committed. Losing the
    /// response does not prove a rollback, so the write must not be blindly repeated.
    /// Check <see cref="LatticeException.OperationId"/> with
    /// <see cref="ILatticeDatabase.GetOperationStatusAsync"/>. To resubmit the same
    /// request, pass that ID as <c>repeatOf</c> to the overload of the same write.
    /// </summary>
    /// <remarks>
    /// A Durable master that loses the answer to a commit waits for its store and settles the
    /// commit by its operation ID; it reports this error only when it could not do so within
    /// <see cref="LatticeDatabaseOptions.PersistenceRecoveryTimeout"/>. It faults then, unless the store
    /// answers and does not confirm (<see cref="LatticeStatusReasonEnum.StoreNotConfirming"/>). In that
    /// case it stays Ready and settles the commit once the store confirms again; the status of the ID
    /// is <see cref="LatticeOperationStateEnum.Unknown"/> until then.
    /// A write is reported so as well when the instance became
    /// <see cref="LatticeDatabaseStateEnum.Faulted"/> during its publication, or during the
    /// publication of a write taken for storage together with it and before it: storage took the
    /// write, and the instance cannot show it. For a write through a child, the master may have received the
    /// entire request even if the send reported an error. If the child closes or the
    /// connection ends before the child can establish the outcome, check what happened
    /// before submitting another write. This includes expiry of the receive deadline
    /// <see cref="LatticeDatabaseOptions.PeerSilenceTimeout"/> or a dispatched
    /// write's <see cref="LatticeDatabaseOptions.SlowPeerTimeout"/>.
    /// </remarks>
    IndeterminateOutcome = 8,

    /// <summary>
    /// The instance cannot serve the operation in its current state, for example
    /// while opening or after a fault.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A wait for a position interrupted by close also reports this error.
    /// A write the master has started reaches its outcome. A pending
    /// <see cref="ILatticeDatabase.OpenAsync"/> is cancelled.
    /// </para>
    /// <para>
    /// On a Durable master a write reports this error, and the master stays Ready, when storage
    /// rolled back its commit with certainty: nothing of this call was written, it stored no
    /// operation receipt, and the same request may be submitted again. A repeat reports it too
    /// when storage did not answer whether an earlier call with its operation ID is stored. That
    /// call may have run, so send the same request again with the same ID, never as a new write:
    /// the repeat then returns its outcome instead of running it twice. A master that could not
    /// take the leadership of its store back within
    /// <see cref="LatticeDatabaseOptions.PersistenceRecoveryTimeout"/> reports this error to the
    /// writes that waited for it, and faults. If the store answers and does not confirm, the master
    /// stays Ready (<see cref="LatticeStatusReasonEnum.StoreNotConfirming"/>), and the writes can be
    /// submitted again once it confirms.
    /// </para>
    /// <para>
    /// For a write through a child this means the master could not have executed it.
    /// For example, the child had no connection, the write expired in the queue, only
    /// part of the request could have arrived, or the master confirmed, when it closed or
    /// became Faulted, that it did not execute the write. Lattice does not resubmit it.
    /// </para>
    /// <para>
    /// A child whose memory budget or root slots cannot hold its initial load reports this
    /// error from <see cref="ILatticeDatabase.OpenAsync"/> and closes before it becomes ready.
    /// </para>
    /// <para>
    /// A child that has lost its master reports every write and lock request so until it is
    /// connected again. It connects by itself, and goes on serving its reads meanwhile. When its last
    /// attempt got no valid answer from a master, the <see cref="Exception.InnerException"/> of this
    /// error says why. When a master answered and refused the child, there is none, and
    /// <see cref="ILatticeDatabase.GetLocalStatus"/> gives the reason. Two of its reasons need you: with
    /// <see cref="LatticeStatusReasonEnum.MasterRefused"/>, let the child reach the right master, and
    /// with <see cref="LatticeStatusReasonEnum.SchemaChanged"/>, close the child and open a new one.
    /// </para>
    /// <para>
    /// A child that was away for too long loads the whole database again by itself. Reads report this
    /// error once that load has taken longer than
    /// <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/>, and a write or a lock request reports it
    /// at once, without an <see cref="Exception.InnerException"/>, and was not executed. An enumeration
    /// or a search that began before the load reports it at its next step: begin it again.
    /// </para>
    /// <para>
    /// The child becomes ready again by itself, except in these cases, which
    /// <see cref="ILatticeDatabase.GetLocalStatus"/> shows. It is
    /// <see cref="LatticeDatabaseStateEnum.Faulted"/>: close it and open a new one. Its reason is
    /// <see cref="LatticeStatusReasonEnum.MasterRefused"/> or
    /// <see cref="LatticeStatusReasonEnum.SchemaChanged"/>: do as the text of that reason says. The reason
    /// <see cref="LatticeStatusReasonEnum.ViewCallback"/> does not go away: a view callback of the
    /// application does not return. Or the reason <see cref="LatticeStatusReasonEnum.ReloadFailed"/> does
    /// not go away: the <see cref="Exception.InnerException"/> of a read that reports this error is then
    /// what ended the load.
    /// </para>
    /// </remarks>
    Unavailable = 9,

    /// <summary>
    /// The node could not confirm the required position in time. Nothing stale was
    /// returned. When <see cref="LatticeException.CommittedPosition"/> is set, the master
    /// committed the write. Do not repeat it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A child cannot tell a write that a failover of the store lost from one it has yet to
    /// receive, when it does not know the master that wrote it. If the same position keeps timing
    /// out on a connected child, wait for it on the master, which answers at once with
    /// <see cref="HistoryMismatch"/> when it does not hold the write.
    /// </para>
    /// <para>
    /// The loss of its master does not end a wait on a child: the wait succeeds when the child is
    /// back in time. Once the child knows a write committed, it reports this error with the position
    /// if it closes or faults before it can confirm application, or if the separate synchronization
    /// wait expires. The message explains why the application wait ended when known, and the inner
    /// exception preserves the failure of that wait.
    /// </para>
    /// </remarks>
    SynchronizationTimeout = 11,

    /// <summary>
    /// The database does not hold what the position or operation ID names. It belongs to another
    /// database history, for example to a MemoryOnly master that has restarted, or, for a
    /// position, a failover of the store lost its write. Waiting again does not help: drop the
    /// position and read what the database holds now.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A child that has lost its master may itself hold the replaced database. Before you drop the
    /// position, look at <see cref="ILatticeDatabase.GetLocalStatus"/>: unless the child is ready and
    /// connected, wait on another node, or until this one is. A child whose master has
    /// another schema (<see cref="LatticeStatusReasonEnum.SchemaChanged"/>) does not connect again while
    /// the master has that schema: close the child, open a new one and wait there. Positions of
    /// different histories are never compared. A store remembers the last 1,000 times a master opened
    /// it and wrote something, the current one among them. A master refuses a position from before them
    /// as well, though its write was not lost.
    /// </para>
    /// <para>
    /// Through a child a new write can end in this error too, not only a repeat: the child loaded a
    /// database of another history, as after a restart of an in-memory master, while the call was under
    /// way. The new write was not executed. Read again what it depends on, and submit it as a new write if
    /// it is still wanted.
    /// </para>
    /// </remarks>
    HistoryMismatch = 12,

    /// <summary>
    /// The write would give two entities the same value in a unique index. Nothing was
    /// written; a write batch is refused as a whole. <see cref="LatticeException.IndexName"/>
    /// names the index; <see cref="Schema.LatticeIndex.IsUnique"/> states the rule.
    /// </summary>
    UniqueConstraintViolation = 13,

    /// <summary>
    /// A read would have exceeded a limit of the database options: of the temporary memory it
    /// may use, <see cref="LatticeDatabaseOptions.ReadMemoryLimit"/>, or of the time it may
    /// spend inside the engine, <see cref="LatticeDatabaseOptions.ReadTimeLimit"/>.
    /// <see cref="LatticeException.Limit"/> names the limit. What the read returned before
    /// stays valid, but the read did not complete and never ends as if it had.
    /// </summary>
    ReadLimitExceeded = 14,

    /// <summary>
    /// A partial update encountered an absent owned parent, a null collection for an element
    /// command or a List position outside the range of its command. Nothing was written.
    /// </summary>
    UpdateTargetMissing = 15,

    /// <summary>
    /// This ID already identifies a different request. The attempted repeat had no effect.
    /// Check the original inputs before trying again.
    /// </summary>
    OperationConflict = 16,

    /// <summary>
    /// The master can no longer accept this ID. The attempt had no effect, but a previous
    /// attempt may have committed. Reconcile before deciding whether to make a new write. A new
    /// write, submitted without an ID to repeat, can get this too when it reaches the master after
    /// the window of its new ID, as a write through a child can, also when the store confirmed
    /// nothing for that long: unless that ID was repeated elsewhere, nothing executed it. Submit
    /// it again as a new write after a short pause, since the child may need a moment before its new
    /// IDs are accepted, and widen <see cref="LatticeDatabaseOptions.OperationRetention"/> if this recurs.
    /// </summary>
    OperationExpired = 17,

    /// <summary>
    /// A persistence provider reports that its session no longer leads the store: the connection
    /// that held the leadership has ended, another master advanced the store's leadership
    /// number, or the store no longer holds everything the session saw confirmed. Nothing the
    /// call would have changed took effect.
    /// </summary>
    /// <remarks>
    /// Only an <see cref="ILatticePersistenceSession"/> reports this error, to the engine. An
    /// application never receives it: the master takes the leadership back with
    /// <see cref="ILatticePersistenceSession.ConfirmLeadershipAsync"/>, or becomes
    /// <see cref="LatticeDatabaseStateEnum.Faulted"/> and reports
    /// <see cref="Unavailable"/> to the writes it could not complete. It is public because a
    /// persistence provider is an assembly of its own that reports it.
    /// </remarks>
    LeadershipLost = 18,

    /// <summary>
    /// The master could not grant the requested advisory lock within the contention
    /// timeout. No lock was acquired. A TryAcquire call returns null in this case.
    /// </summary>
    LockAcquisitionTimeout = 19,
}
