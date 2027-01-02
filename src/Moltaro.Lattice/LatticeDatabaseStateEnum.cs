namespace Moltaro.Lattice;

/// <summary>
/// Lifecycle state of a database instance. Reads and writes are served only in
/// <see cref="Ready"/>.
/// </summary>
/// <remarks>
/// A master becomes <see cref="Ready"/> once. A child can leave <see cref="Ready"/> and return to it by
/// itself: when its master no longer holds the changes it lacks
/// (<see cref="LatticeStatusReasonEnum.ReloadRequired"/>), it loads the database again and passes through
/// <see cref="Loading"/> and <see cref="CatchingUp"/> as in its open, and through
/// <see cref="Connecting"/> if it loses its master meanwhile. The instance stays the same, and the sets,
/// indexes, updates and batches taken from it before stay usable. A read that begins during the load
/// waits for as long as <see cref="LatticeDatabaseOptions.ReloadReadTimeout"/> allows. A child that only
/// loses its connection stays <see cref="Ready"/>.
/// </remarks>
public enum LatticeDatabaseStateEnum
{
    /// <summary>The instance has been created and not opened yet.</summary>
    Created = 0,

    /// <summary>
    /// A child is establishing the connection to its master: in its open, or because it lost its master,
    /// or its load failed, while it loaded the database again. In the second case the reason in
    /// <see cref="ILatticeDatabase.GetLocalStatus"/> says why it is not back.
    /// </summary>
    Connecting = 1,

    /// <summary>
    /// The database state is being loaded and local indexes are being built: from durable
    /// storage on a master, from the master on a child.
    /// </summary>
    Loading = 2,

    /// <summary>
    /// The loaded state is being brought forward: a master replays its committed journal
    /// tail, a child applies changes up to its readiness position.
    /// </summary>
    CatchingUp = 3,

    /// <summary>The complete database and its indexes are available.</summary>
    Ready = 4,

    /// <summary>
    /// The instance has stopped because it can no longer guarantee coherent local state, for
    /// example because publication or automatic maintenance failed during a change, or because the
    /// memory of a child did not hold the database when the child had to load it again
    /// (<see cref="LatticeStatusReasonEnum.Memory"/>).
    /// New data operations report <see cref="LatticeErrorEnum.Unavailable"/>.
    /// <see cref="ILatticeDatabase.GetLocalStatus"/> and <see cref="ILatticeDatabase.CloseAsync"/>
    /// remain available. Close it and create a new instance to recover.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No read returns a mixture of two states of an entity, and none is left waiting. A read that
    /// overlaps the publication that failed returns the state before the write, the whole state of
    /// the write, or <see cref="LatticeErrorEnum.Unavailable"/>; a read that begins after the
    /// instance is Faulted reports <see cref="LatticeErrorEnum.Unavailable"/>.
    /// Once a read reports <see cref="LatticeErrorEnum.Unavailable"/> because the instance faulted,
    /// <see cref="ILatticeDatabase.State"/> reports <see cref="Faulted"/> until the instance closes.
    /// </para>
    /// <para>
    /// On a master, a write published before the fault keeps its result. A write taken for
    /// storage that the master cannot publish reports <see cref="LatticeErrorEnum.IndeterminateOutcome"/>.
    /// If automatic maintenance, or a failure that ended the master's background work on its store,
    /// faults the master while storage is pending, this applies even when storage later succeeds.
    /// When storage or publication itself fails, the first affected write carries the cause as its <see cref="Exception.InnerException"/>. Writes that had
    /// not yet been handed to storage did not run and report <see cref="LatticeErrorEnum.Unavailable"/>.
    /// The instance may retain resources prepared for those writes until close.
    /// </para>
    /// <para>
    /// A child preserves confirmed outcomes. An unconfirmed write that may have reached
    /// the master reports <see cref="LatticeErrorEnum.IndeterminateOutcome"/>. If execution
    /// was impossible it reports <see cref="LatticeErrorEnum.Unavailable"/>. For a known
    /// commit awaiting application, see <see cref="LatticeErrorEnum.SynchronizationTimeout"/>.
    /// </para>
    /// <para>
    /// A MemoryOnly instance that faulted has lost its data.
    /// </para>
    /// </remarks>
    Faulted = 5,

    /// <summary>
    /// The instance has stopped admitting new reads and writes. Closing may still be in progress.
    /// Successful completion of <see cref="ILatticeDatabase.CloseAsync"/> guarantees that its native
    /// memory has been released.
    /// </summary>
    Closed = 6,
}
