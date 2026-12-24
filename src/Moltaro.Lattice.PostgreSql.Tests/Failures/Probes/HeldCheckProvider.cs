namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// A provider that passes each open to the store it is given and, inside the engine's check of the stored catalog,
// where the open holds the store and has changed nothing of it (ILatticePersistenceProvider.OpenAsync), runs the hold
// of the test before the engine's check.
internal sealed class HeldCheckProvider(ILatticePersistenceProvider store, Action hold) : ILatticePersistenceProvider
{
    public ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken) =>
        store.OpenAsync(initialCatalog, catalog =>
        {
            hold();
            checkCatalog(catalog);
        }, leadershipNonce, cancellationToken);
}
