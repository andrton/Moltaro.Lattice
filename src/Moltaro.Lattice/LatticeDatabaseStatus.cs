namespace Moltaro.Lattice;

/// <summary>
/// An immutable observation of one instance. A missing measurement is
/// <see langword="null"/>. Zero means the quantity was known to be zero.
/// </summary>
/// <remarks>
/// Lifecycle, connection and reason describe compatible states. Individual counters
/// can change during sampling. The observation does not retain the instance, its
/// data or exceptions. It gives no freshness guarantee for a subsequent read.
/// </remarks>
public sealed class LatticeDatabaseStatus
{
    internal LatticeDatabaseStatus(
        LatticeRoleEnum role,
        LatticeDatabaseStateEnum state,
        DateTimeOffset observedAtUtc,
        LatticePosition? position,
        LatticeConnectionStateEnum connection,
        LatticeStatusReasonEnum reason,
        LatticeMaintenanceFailureEnum maintenanceFailure,
        long? memoryLimitBytes,
        long? memoryUsedBytes,
        long? pendingDeliveryBytes,
        int? queuedWrites,
        int? checkpointFailures)
    {
        Role = role;
        State = state;
        ObservedAtUtc = observedAtUtc;
        Position = position;
        Connection = connection;
        Reason = reason;
        MaintenanceFailure = maintenanceFailure;
        MemoryLimitBytes = memoryLimitBytes;
        MemoryUsedBytes = memoryUsedBytes;
        PendingDeliveryBytes = pendingDeliveryBytes;
        QueuedWrites = queuedWrites;
        CheckpointFailures = checkpointFailures;
    }

    /// <summary>The configured role of this instance.</summary>
    public LatticeRoleEnum Role { get; }

    /// <summary>The lifecycle state observed locally.</summary>
    public LatticeDatabaseStateEnum State { get; }

    /// <summary>The UTC time when sampling completed.</summary>
    public DateTimeOffset ObservedAtUtc { get; }

    /// <summary>
    /// While Ready, the last position published by this master or applied by this child,
    /// even when disconnected. A child's position alone cannot tell how far behind it is.
    /// </summary>
    public LatticePosition? Position { get; }

    /// <summary>The state of the link to the master as seen by this instance.</summary>
    public LatticeConnectionStateEnum Connection { get; }

    /// <summary>The current reason for a pause, loss of connection or local fault.</summary>
    public LatticeStatusReasonEnum Reason { get; }

    /// <summary>Whether automatic maintenance failed, even after the instance closes.</summary>
    public LatticeMaintenanceFailureEnum MaintenanceFailure { get; }

    /// <summary>
    /// The effective memory limit in bytes once known, including during load and on fault.
    /// Unavailable before opening and after close.
    /// </summary>
    public long? MemoryLimitBytes { get; }

    /// <summary>
    /// Bytes charged against the known limit, including reservations. A delete can use
    /// reserve space and temporarily raise this above <see cref="MemoryLimitBytes"/>.
    /// Unavailable before opening and after close.
    /// </summary>
    public long? MemoryUsedBytes { get; }

    /// <summary>
    /// On a Ready master, transaction bytes retained for delivery, counted once
    /// across all children and excluding spare capacity. Otherwise unavailable.
    /// </summary>
    public long? PendingDeliveryBytes { get; }

    /// <summary>
    /// A Ready master counts admitted writes awaiting a decision, excluding waits
    /// before admission. A Ready child counts writes awaiting the sender, excluding
    /// sends in progress and requests awaiting replies. A batch counts once.
    /// Unavailable outside Ready.
    /// </summary>
    public int? QueuedWrites { get; }

    /// <summary>
    /// On a Ready Durable master, how many checkpoints in a row have failed since the last one
    /// that succeeded: zero while the checkpoint works. Otherwise unavailable.
    /// </summary>
    /// <remarks>
    /// A failed checkpoint harms no write: writes go on, and the journal after the saved base
    /// keeps every change, so nothing is lost. The checkpoint is tried again after a pause that
    /// doubles from 100 milliseconds up to <see cref="LatticeDatabaseOptions.CheckpointAge"/>.
    /// While the store has not returned from two calls of earlier checkpoints, each one that is due
    /// fails without a call. While it fails, the journal grows and a reopen replays more of it, so a
    /// count that keeps rising calls for a look at the store.
    /// </remarks>
    public int? CheckpointFailures { get; }
}
