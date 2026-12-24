using Moltaro.Lattice.PostgreSql;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.TestNode;

// Passes every call to the PostgreSQL store, except that the second save of the saved base
// never reaches it: it reports that it started and waits until the process is killed.
internal sealed class HeldSaveProvider(string connectionString, string store) : ILatticePersistenceProvider
{
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public byte[] Catalog { get; private set; } = null!;

    // Completes when the second save started; the first one has committed by then.
    public Task Held => _held.Task;

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken)
    {
        var session = await new LatticePostgreSqlProvider(connectionString, store).OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken);
        Catalog = session.Catalog.ToArray();
        return new Session(session, _held);
    }

    private sealed class Session(ILatticePersistenceSession inner, TaskCompletionSource held) : PassingSession(inner)
    {
        private int _saves;

        public override async ValueTask SaveBaseAsync(
            ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots, Action reportProgress, CancellationToken cancellationToken)
        {
            if (++_saves == 2)
            {
                held.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            await base.SaveBaseAsync(removedRootIds, roots, reportProgress, cancellationToken);
        }
    }
}
