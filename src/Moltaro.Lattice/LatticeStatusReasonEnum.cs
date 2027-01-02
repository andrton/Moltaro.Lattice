namespace Moltaro.Lattice;

/// <summary>
/// The local reason for a pause, a lost connection, a store that does not confirm or a fault. A
/// confirmed loss takes precedence over a pause, and a local fault over every other reason.
/// </summary>
public enum LatticeStatusReasonEnum
{
    /// <summary>No current pause, loss or fault. Includes created and closed instances.</summary>
    None = 0,

    /// <summary>The child knows it has lost its master but cannot identify the cause.</summary>
    Unknown = 1,

    /// <summary>
    /// A ready child has paused replication until it has enough memory to continue. On a child that
    /// is <see cref="LatticeDatabaseStateEnum.Connecting"/>: it loads the database again, its memory did
    /// not hold the new data, and it tries once more. On a child that is
    /// <see cref="LatticeDatabaseStateEnum.Faulted"/>: it had to load the database again, and its
    /// memory did not hold the new data at either of two attempts.
    /// </summary>
    /// <remarks>
    /// The pause ends by itself. The fault does not, and the child tries nothing more: it has too
    /// little memory for this database. Raise <see cref="LatticeDatabaseOptions.MemoryLimit"/>, or
    /// give the process more memory, then close the child and open a new one.
    /// </remarks>
    Memory = 2,

    /// <summary>The child has paused replication until a slot for an entity becomes available.</summary>
    RootSlots = 3,

    /// <summary>
    /// The master told the child that it ends, because it closed or became
    /// <see cref="LatticeDatabaseStateEnum.Faulted"/>. The child connects again by itself, to this master once it is opened
    /// again or to another one at its address.
    /// </summary>
    MasterClosed = 4,

    /// <summary>The transport failed. This does not identify a cause on the master.</summary>
    ConnectionLost = 5,

    /// <summary>
    /// A forwarded write or status lookup timed out after the sender took it and ended the link.
    /// A timeout while still queued leaves the link alone.
    /// </summary>
    WriteTimeout = 6,

    /// <summary>This instance can no longer guarantee coherent local state.</summary>
    Faulted = 7,

    /// <summary>
    /// A ready child waited <see cref="LatticeDatabaseOptions.PeerSilenceTimeout"/>
    /// and read no byte from its master. The child stays ready for local reads but is disconnected.
    /// It connects again by itself.
    /// </summary>
    /// <remarks>
    /// A child that loads the database again, and has let go of its old data, reports it when no byte
    /// arrived for <see cref="LatticeDatabaseOptions.OpenTimeout"/>. It is then
    /// <see cref="LatticeDatabaseStateEnum.Connecting"/>, has nothing to serve, and tries again by itself.
    /// </remarks>
    MasterTimeout = 8,

    /// <summary>
    /// The instance this child reached answered and refused it: it serves a database of another
    /// <see cref="LatticeDatabaseOptions.DatabaseName"/>, it is not a master, or the two run versions
    /// of Lattice whose formats differ. Somebody has to correct the address, the options or the
    /// version of one of the two. The child stays ready for local reads, which can be stale, and asks
    /// again every <see cref="LatticeDatabaseOptions.LongestReconnectPause"/>, so it comes back by
    /// itself once the master accepts it. The reason stays until a master answers again, also when an
    /// attempt reaches nobody. A child that is still opening does not report this reason: its open
    /// fails at once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A child that loads the database again has let go of its old data. If such a child is refused, it
    /// is <see cref="LatticeDatabaseStateEnum.Connecting"/> with this reason and has nothing to serve:
    /// reads wait as <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/> says.
    /// </para>
    /// <para>
    /// A master whose version is too different to read the request of the child ends the connection
    /// without an answer. The child then keeps the reason of its loss, such as
    /// <see cref="MasterClosed"/>, <see cref="ConnectionLost"/> or <see cref="MasterTimeout"/>: it says
    /// how the connection ended, not why the child is not back.
    /// </para>
    /// </remarks>
    MasterRefused = 9,

    /// <summary>
    /// The child cannot go on from its position. Its master no longer holds the changes the child
    /// lacks, or does not have the state the child holds: the child was away for too long, an
    /// in-memory master was opened again, a durable master was opened again and the child lacked a
    /// change or somebody wrote before it was back, or a failover of the store lost writes. The child
    /// loads the current data by itself. Until the first of it arrives, the child stays ready for local
    /// reads, which are stale. A master with another schema is not this reason but
    /// <see cref="SchemaChanged"/>: the child cannot load that database.
    /// </summary>
    /// <remarks>
    /// The child reports this reason from the answer of its master until the load begins, also while it
    /// waits for its turn among other children that load
    /// (<see cref="LatticeDatabaseOptions.ConcurrentChildLoadLimit"/>). The load itself shows as
    /// <see cref="LatticeDatabaseStateEnum.Loading"/>.
    /// </remarks>
    ReloadRequired = 10,

    /// <summary>
    /// The child has to load the database again and waits for a view callback of the application that
    /// still reads the old data (<see cref="Access.ILatticeSet.TryView{TKey, TResult}"/>). The load goes
    /// on once the callback returns. Until then reads wait as
    /// <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/> says.
    /// </summary>
    /// <remarks>
    /// The wait has no time limit, because the memory a callback reads cannot be taken from it. If
    /// this reason stays, a callback does not return: look for one that waits, does I/O or calls the
    /// database.
    /// </remarks>
    ViewCallback = 11,

    /// <summary>
    /// The master has another schema than this child, for example because it was opened again by a new
    /// version of the application. A child keeps the schema it was opened with and cannot load this
    /// database. It stays ready for local reads, which are stale, for as long as it still has its old
    /// data. Close it and open a new one, which takes the schema of the master.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The child asks again every <see cref="LatticeDatabaseOptions.LongestReconnectPause"/>. Once a
    /// master has the schema of the child again, as after a deployment that was rolled back, the child
    /// comes back by itself, and loads the database of that master if it has to. Until a master answers,
    /// the reason stays, also when an attempt reaches nobody.
    /// </para>
    /// <para>
    /// A child that loads the database again has let go of its old data. If it meets another schema then,
    /// because its connection was lost during the load, it is
    /// <see cref="LatticeDatabaseStateEnum.Connecting"/> with this reason and has nothing to serve: reads
    /// wait as <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/> says.
    /// </para>
    /// </remarks>
    SchemaChanged = 12,

    /// <summary>
    /// The child has to load the database again, and its last load failed although the master had
    /// answered and the load had begun. The cause is neither the connection nor the memory nor a
    /// refusal of the master: what arrived was not valid, or the child itself failed. The child has
    /// nothing to serve and tries again by itself, at most
    /// <see cref="LatticeDatabaseOptions.LongestReconnectPause"/> after each failure.
    /// </summary>
    /// <remarks>
    /// <para>
    /// To see the cause, read an entity. The read ends with
    /// <see cref="LatticeErrorEnum.Unavailable"/> once
    /// <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/> has passed, and its
    /// <see cref="Exception.InnerException"/> is that failure. A later load that only lost its
    /// connection does not replace it: the exception is that of the last load that failed by itself.
    /// If the reason does not go away, compare the versions of Lattice on the two nodes, and report it
    /// to the project with that exception.
    /// </para>
    /// <para>
    /// The reason stays until the child is ready again, also while the next load runs and when an
    /// attempt reaches nobody, unless a more exact one takes its place: <see cref="MasterRefused"/>,
    /// <see cref="SchemaChanged"/> or <see cref="Memory"/>.
    /// </para>
    /// </remarks>
    ReloadFailed = 13,

    /// <summary>
    /// The store of this Durable master answers and does not confirm what the master sends, mostly
    /// because it waits for a synchronous standby that is away. The master stays
    /// <see cref="LatticeDatabaseStateEnum.Ready"/> and serves reads. It confirms no write until the
    /// store confirms again: a write waits for at most
    /// <see cref="LatticeDatabaseOptions.PersistenceRecoveryTimeout"/> and one
    /// <see cref="LatticeDatabaseOptions.PersistenceAttemptTimeout"/>, and then reports
    /// <see cref="LatticeErrorEnum.Unavailable"/>, or <see cref="LatticeErrorEnum.IndeterminateOutcome"/>
    /// if it may be in the store.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Bring the standby back, or take it out of <c>synchronous_standby_names</c> on purpose, which
    /// gives up its copy of every later write. The master then goes on by itself, and the reason goes
    /// away. A master that nobody writes to notices within about a minute that its store stopped
    /// confirming.
    /// </para>
    /// <para>
    /// Without a standby that is away, another session holds the store: an instance that is just opening
    /// it, or an earlier connection of this master that the server has not ended yet. Both end by
    /// themselves. If that instance completes its open, it is the new master, and this one becomes
    /// <see cref="LatticeDatabaseStateEnum.Faulted"/>. The store can also have refused the confirmation,
    /// as when its disk is full. The exception of a refused write carries the last answer of the store
    /// as its inner exception.
    /// </para>
    /// <para>
    /// The database may have moved on without this master. If the standby was promoted and another
    /// master works there, this one stays ready with this reason, and it and its children serve old
    /// data until somebody closes it. So close the old master before a promotion or right after it. An
    /// application that must not serve such reads takes the node out of service on this reason.
    /// </para>
    /// </remarks>
    StoreNotConfirming = 14,
}
