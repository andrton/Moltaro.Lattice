namespace Moltaro.Lattice;

/// <summary>One grant of a named advisory lock. Dispose it with <c>await using</c>.</summary>
/// <remarks>
/// Await all protected writes before disposal. The grant survives awaits and has no
/// time limit. Repeated or concurrent disposal releases it only once. Disposal normally
/// waits for confirmation from the master. If confirmation is lost, the child ends
/// the connection and signals loss for its handles. Disposal then returns even if
/// the master has yet to detect the loss. An earlier write with an uncertain outcome
/// can still delay the next holder until the write settles.
/// </remarks>
public interface ILatticeLockHandle : IAsyncDisposable
{
    /// <summary>The exact name supplied at acquisition.</summary>
    string Name { get; }

    /// <summary>The mode granted for this acquisition.</summary>
    LatticeLockModeEnum Mode { get; }

    /// <summary>
    /// Signals detected loss of the grant, including connection loss. Ordinary
    /// release does not signal it. Reconnecting never restores a lost grant.
    /// </summary>
    /// <remarks>
    /// Stop protected work on loss. Detection may lag behind the master's decision.
    /// The token cannot stop a write already submitted or undo its effects.
    /// </remarks>
    CancellationToken LockLostToken { get; }
}
