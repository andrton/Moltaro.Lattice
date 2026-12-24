namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Opening;

// A provider that passes each open to the store it is given and records what the engine's check of the stored
// catalog threw inside the open (ILatticePersistenceProvider.OpenAsync), and how many sessions the opens gave
// back to the engine. The tests call it from one thread at a time.
internal sealed class CheckedOpens(ILatticePersistenceProvider store) : ILatticePersistenceProvider
{
    public List<Exception> Refusals { get; } = [];

    public int Sessions { get; private set; }

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken)
    {
        var session = await store.OpenAsync(initialCatalog, catalog =>
        {
            try
            {
                checkCatalog(catalog);
            }
            catch (Exception refusal)
            {
                Refusals.Add(refusal);
                throw;
            }
        }, leadershipNonce, cancellationToken);

        Sessions++;
        return session;
    }
}
