namespace Moltaro.Lattice;

/// <summary>
/// Holds exclusive leadership of one store for the lifetime of an open Durable master.
/// The engine closes the session once, including when startup fails after acquisition.
/// </summary>
public interface ILatticePersistenceSession
{
    /// <summary>
    /// The complete stored catalog. The session owns these bytes and keeps them stable
    /// until close completes.
    /// </summary>
    ReadOnlyMemory<byte> Catalog { get; }

    /// <summary>
    /// Releases leadership and all session resources before completing. On cancellation,
    /// even at entry, discard the leadership connection immediately. Never return a live
    /// leadership connection to a pool.
    /// </summary>
    /// <exception cref="OperationCanceledException">Graceful release was cancelled.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.Unavailable"/> if graceful release failed.
    /// </exception>
    ValueTask CloseAsync(CancellationToken cancellationToken);
}
