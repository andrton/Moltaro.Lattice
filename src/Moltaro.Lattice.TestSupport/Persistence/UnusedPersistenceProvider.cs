namespace Moltaro.Lattice.TestSupport.Persistence;

// Validating options and creating an instance must perform no provider I/O.
internal sealed class UnusedPersistenceProvider : ILatticePersistenceProvider
{
    public ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The store must remain unopened.");
}
