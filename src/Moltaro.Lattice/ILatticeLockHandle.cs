namespace Moltaro.Lattice;

/// <summary>One grant of a named advisory lock. Dispose it with <c>await using</c>.</summary>
/// <remarks>
/// <para>
/// Await all protected writes before disposal. The grant survives awaits and has no
/// time limit. Repeated or concurrent disposal releases it only once.
/// </para>
/// <para>
/// On the master, an earlier write with an uncertain outcome can delay release.
/// If the wait reaches <see cref="LatticeDatabaseOptions.SlowPeerTimeout"/>,
/// <see cref="LockLostToken"/> signals loss and disposal completes. Conflicting
/// requests still wait until the write publishes or can no longer publish.
/// </para>
/// <para>
/// A child waits up to the same limit for release confirmation. If confirmation
/// is lost, it ends the original connection and signals loss for its handles.
/// Disposal then returns even if the master has yet to detect the loss.
/// </para>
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
    /// <para>
    /// Stop protected work on loss. Detection may lag behind the master's decision.
    /// The token cannot stop a write already submitted or undo its effects.
    /// </para>
    /// <para>
    /// A master gives up a child it has heard nothing from for the master's
    /// <see cref="LatticeDatabaseOptions.PeerSilenceTimeout"/>. A child whose process was frozen
    /// learns of it here after it runs again, a child that is cut off from the network after its
    /// own value. Another caller may hold the lock by then.
    /// </para>
    /// </remarks>
    CancellationToken LockLostToken { get; }
}
