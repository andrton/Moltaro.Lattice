namespace Moltaro.Lattice;

/// <summary>
/// The local reason for a pause, a lost connection or a fault. A confirmed loss
/// takes precedence over a pause and a local fault takes precedence over both.
/// </summary>
public enum LatticeStatusReasonEnum
{
    /// <summary>No current pause, loss or fault. Includes created and closed instances.</summary>
    None = 0,

    /// <summary>The child knows it has lost its master but cannot identify the cause.</summary>
    Unknown = 1,

    /// <summary>
    /// A ready child has paused replication until it has enough memory to continue. On a child that
    /// is <see cref="LatticeDatabaseStateEnum.Faulted"/>: it had to load the database again, and its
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

    /// <summary>The child received and validated an orderly close from the master.</summary>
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
    /// A master whose version is too different to read the request of the child ends the connection
    /// without an answer. The child then keeps the reason of its loss, such as
    /// <see cref="MasterClosed"/>, <see cref="ConnectionLost"/> or <see cref="MasterTimeout"/>: it says
    /// how the connection ended, not why the child is not back.
    /// </remarks>
    MasterRefused = 9,

    /// <summary>
    /// The child cannot go on from its position. Its master no longer holds the changes the child
    /// lacks, or does not have the state the child holds: the child was away for too long, an
    /// in-memory master was opened again, a durable master was opened again and the child lacked a
    /// change or somebody wrote before it was back, or a failover of the store lost writes. The child
    /// loads the current data by itself. Until the first of it arrives, the child stays ready for local
    /// reads, which are stale.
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
}
