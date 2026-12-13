namespace Moltaro.Lattice;

/// <summary>
/// The first unexpected failure in automatic maintenance, retained through close.
/// Normal resource pressure, skipped work and cancellation on close leave this unchanged.
/// </summary>
public enum LatticeMaintenanceFailureEnum
{
    /// <summary>No unexpected failure has been observed.</summary>
    None = 0,

    /// <summary>
    /// The worker stopped outside a change to storage. Service can continue,
    /// but the instance can run short of memory without maintenance.
    /// </summary>
    StoppedBeforeMutation = 1,

    /// <summary>
    /// A change to storage may be incomplete. The instance faulted to prevent further use.
    /// </summary>
    IntegrityUncertain = 2,
}
