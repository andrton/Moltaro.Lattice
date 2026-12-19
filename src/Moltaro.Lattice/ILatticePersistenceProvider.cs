namespace Moltaro.Lattice;

/// <summary>
/// Selects one persistent store. A Durable master asks the configured provider for
/// exclusive leadership each time it opens. The engine owns the catalog format.
/// </summary>
public interface ILatticePersistenceProvider
{
    /// <summary>
    /// Takes leadership, advances the store's leadership number and returns a session
    /// bound to that number. An existing store always supplies its own catalog.
    /// </summary>
    /// <param name="initialCatalog">
    /// Opaque bytes to install atomically with initial leadership only for a new store,
    /// or null to require an existing store. The provider may borrow these bytes until
    /// this call completes. Never initialize over a damaged or incomplete store.
    /// </param>
    /// <param name="checkCatalog">
    /// The engine's check of the stored catalog. For an existing store the provider calls it
    /// once with the stored catalog, after it holds the store exclusively and before it advances
    /// the leadership number or changes anything. An exception from the check ends the open:
    /// the provider releases the store with nothing changed and rethrows that exception
    /// unchanged, not wrapped in another. For a new store it is not called: the store is
    /// installed with <paramref name="initialCatalog"/>. The bytes are borrowed for the call.
    /// </param>
    /// <param name="cancellationToken">Bounds acquisition, including provider I/O.</param>
    /// <remarks>
    /// Release acquired resources before reporting failure or cancellation. A lost
    /// reply to initialization may leave a complete store for a later open.
    /// Only initial connection negotiation may outlive cancellation, up to a finite
    /// driver timeout. In that case issue no store commands, acquire no leadership,
    /// execute no work and discard the connection as soon as negotiation ends.
    /// Let whatever <paramref name="checkCatalog"/> throws, of whatever type, reach the caller
    /// unchanged.
    /// </remarks>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/> if a new store needs a catalog.
    /// <see cref="LatticeErrorEnum.Unavailable"/> if the store cannot be opened, including
    /// damage and competing leadership. Refuse a competitor immediately and identify
    /// the occupied store in the reason.
    /// </exception>
    /// <exception cref="OperationCanceledException">Acquisition was cancelled.</exception>
    ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, CancellationToken cancellationToken);
}
