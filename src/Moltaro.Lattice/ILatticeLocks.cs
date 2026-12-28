namespace Moltaro.Lattice;

/// <summary>
/// Cooperative shared and exclusive locks within one database.
/// </summary>
/// <remarks>
/// <para>
/// Each acquisition has a distinct owner, even on the same thread or connection.
/// There is no recursive privilege or mode conversion. The master grants requests
/// in arrival order, allowing consecutive shared requests together. A waiting
/// exclusive request holds back new readers. Acquire several names in a consistent
/// order to avoid deadlocks.
/// </para>
/// <para>
/// The name is compared ordinally, with case and whitespace preserved. A null name
/// throws <see cref="ArgumentNullException"/>. An empty or whitespace-only name,
/// malformed Unicode or a name longer than 65,512 UTF-8 bytes throws
/// <see cref="ArgumentException"/>. An explicit timeout
/// outside zero through one day throws <see cref="ArgumentOutOfRangeException"/>.
/// Argument errors are synchronous.
/// </para>
/// <para>
/// The timeout bounds contention at the master. Zero checks eligibility once.
/// A child needs a reply even for an immediate try. Its reply deadline from
/// submission is the contention allowance plus <see cref="LatticeDatabaseOptions.SlowPeerTimeout"/>.
/// Local catch-up uses <see cref="LatticeDatabaseOptions.SynchronizationTimeout"/>. A successful
/// call waits for this instance to apply the master's position at grant, including
/// the previous holder's completed writes. Reads on other instances have no such
/// guarantee. The lock neither creates a snapshot nor prevents uncoordinated writes.
/// </para>
/// <para>
/// Cancellation before delivery gives <see cref="OperationCanceledException"/>.
/// Cancelling later does not release a grant. A closed instance gives
/// <see cref="ObjectDisposedException"/>. A lost connection or missing reply gives
/// <see cref="LatticeException"/> with <see cref="LatticeErrorEnum.Unavailable"/>.
/// While a child loads the database again, a request gives
/// <see cref="LatticeErrorEnum.Unavailable"/> at once.
/// A remote request also gives <see cref="LatticeErrorEnum.Unavailable"/> if it
/// exceeds the memory budget of the child or the master. A refusal by the child reports
/// <see cref="LatticeLimitEnum.Memory"/> in <see cref="LatticeException.Limit"/>.
/// A child failing to catch up in time gives <see cref="LatticeErrorEnum.SynchronizationTimeout"/>.
/// These outcomes arrive through the returned task. Dispose every successful grant.
/// </para>
/// </remarks>
public interface ILatticeLocks
{
    /// <summary>Waits for a shared lock using <see cref="LatticeDatabaseOptions.LockAcquisitionTimeout"/>.</summary>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.LockAcquisitionTimeout"/> on contention at expiry.
    /// See <see cref="ILatticeLocks"/> for errors common to all calls.
    /// </exception>
    ValueTask<ILatticeLockHandle> AcquireSharedAsync(
        string name, CancellationToken cancellationToken = default);

    /// <summary>Waits up to <paramref name="timeout"/> at the master for a shared lock.</summary>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.LockAcquisitionTimeout"/> on contention at expiry.
    /// See <see cref="ILatticeLocks"/> for errors common to all calls.
    /// </exception>
    ValueTask<ILatticeLockHandle> AcquireSharedAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>Waits for an exclusive lock using <see cref="LatticeDatabaseOptions.LockAcquisitionTimeout"/>.</summary>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.LockAcquisitionTimeout"/> on contention at expiry.
    /// See <see cref="ILatticeLocks"/> for errors common to all calls.
    /// </exception>
    ValueTask<ILatticeLockHandle> AcquireExclusiveAsync(
        string name, CancellationToken cancellationToken = default);

    /// <summary>Waits up to <paramref name="timeout"/> at the master for an exclusive lock.</summary>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.LockAcquisitionTimeout"/> on contention at expiry.
    /// See <see cref="ILatticeLocks"/> for errors common to all calls.
    /// </exception>
    ValueTask<ILatticeLockHandle> AcquireExclusiveAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>Tries to take a shared lock without joining the queue.</summary>
    /// <returns>The handle, or null only on confirmed contention. See <see cref="ILatticeLocks"/> for errors.</returns>
    ValueTask<ILatticeLockHandle?> TryAcquireSharedAsync(
        string name, CancellationToken cancellationToken = default);

    /// <summary>Tries to take a shared lock within <paramref name="timeout"/> at the master.</summary>
    /// <returns>The handle, or null only on confirmed contention. See <see cref="ILatticeLocks"/> for errors.</returns>
    ValueTask<ILatticeLockHandle?> TryAcquireSharedAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>Tries to take an exclusive lock without joining the queue.</summary>
    /// <returns>The handle, or null only on confirmed contention. See <see cref="ILatticeLocks"/> for errors.</returns>
    ValueTask<ILatticeLockHandle?> TryAcquireExclusiveAsync(
        string name, CancellationToken cancellationToken = default);

    /// <summary>Tries to take an exclusive lock within <paramref name="timeout"/> at the master.</summary>
    /// <returns>The handle, or null only on confirmed contention. See <see cref="ILatticeLocks"/> for errors.</returns>
    ValueTask<ILatticeLockHandle?> TryAcquireExclusiveAsync(
        string name, TimeSpan timeout, CancellationToken cancellationToken = default);
}
