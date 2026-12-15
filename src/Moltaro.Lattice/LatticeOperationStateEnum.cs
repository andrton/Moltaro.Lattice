namespace Moltaro.Lattice;

/// <summary>What the master can establish about one submitted write.</summary>
public enum LatticeOperationStateEnum
{
    /// <summary>No definitive answer is available. The write may still commit or have committed.</summary>
    Unknown = 0,

    /// <summary>
    /// A MemoryOnly master admitted the write. It may still be running or need an explicit repeat.
    /// A Durable master reports <see cref="Unknown"/> until the write commits.
    /// </summary>
    Pending = 1,

    /// <summary>The master committed the write, including a write that changed nothing.</summary>
    Committed = 2,

    /// <summary>The master rejected the request. Repeating it will return the same rejection.</summary>
    Rejected = 3,

    /// <summary>The ID can no longer be used. Reconcile the outcome before deciding on a new write.</summary>
    Expired = 4,
}
