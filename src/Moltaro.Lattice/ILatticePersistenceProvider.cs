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
    /// <param name="leadershipNonce">
    /// Random bits the engine draws for each call: the low 32 bits of the leadership number this
    /// open takes. A standby that lost the last open takes the same place in the order again. The
    /// nonce still gives the two leaderships different numbers, and so their positions different
    /// names. Store it as given: the engine compares it with the last entry of
    /// <see cref="LatticePersistenceHead.Leaderships"/> and refuses the open when it differs.
    /// </param>
    /// <param name="cancellationToken">Bounds acquisition, including provider I/O.</param>
    /// <remarks>
    /// <para>
    /// The leadership number is one 64-bit value. Its high 32 bits are those of the number before
    /// it plus one, 1 in a new store, and its low 32 bits are <paramref name="leadershipNonce"/>.
    /// Advance it and store its <see cref="LatticePersistenceLeadership"/> in one transaction.
    /// Read the last committed sequence, where the leadership starts, only after the
    /// advance has waited for a commit of the earlier master: read before it, the start could
    /// miss that commit. Replace an entry with the same start, and keep the last 1,000 entries, the
    /// one of this open among them.
    /// </para>
    /// <para>
    /// If a commit can stay unconfirmed and stand all the same, as while a standby is away, make a
    /// commit that changes nothing, and wait until the store has confirmed it, before you advance
    /// the number. A later number ends the master that may still run on the store, also when the
    /// open is then refused.
    /// </para>
    /// <para>
    /// Return a session only once the store has confirmed every commit of the open, as durably as
    /// it is configured to (<see cref="ILatticePersistenceSession"/>). Otherwise fail with
    /// <see cref="LatticeErrorEnum.Unavailable"/> and say so in the reason, never with
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/>: no write of the application is in
    /// question, and the open can be repeated.
    /// </para>
    /// <para>
    /// Release acquired resources before reporting failure or cancellation. A lost
    /// reply to initialization may leave a complete store for a later open.
    /// Only initial connection negotiation may outlive cancellation, up to a finite
    /// driver timeout. In that case issue no store commands, acquire no leadership,
    /// execute no work and discard the connection as soon as negotiation ends.
    /// Let whatever <paramref name="checkCatalog"/> throws, of whatever type, reach the caller
    /// unchanged.
    /// </para>
    /// </remarks>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.InvalidConfiguration"/> if a new store needs a catalog.
    /// <see cref="LatticeErrorEnum.Unavailable"/> if the store cannot be opened, including
    /// damage, competing leadership, a server that only follows another one and a commit that
    /// was not confirmed. Refuse a competitor immediately and identify the occupied store in
    /// the reason.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Acquisition was cancelled, also while a commit of the open waited to be confirmed; the
    /// message then says that it was not.
    /// </exception>
    ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce,
        CancellationToken cancellationToken);
}
