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

    /// <summary>The child has paused replication until it has enough memory to continue.</summary>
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
    /// A ready child could not obtain a complete frame within
    /// <see cref="LatticeDatabaseOptions.MasterSilenceTimeout"/>. The master may
    /// have sent data. The child stays ready for local reads but is disconnected.
    /// Reopen it to resume replication.
    /// </summary>
    MasterTimeout = 8,
}
