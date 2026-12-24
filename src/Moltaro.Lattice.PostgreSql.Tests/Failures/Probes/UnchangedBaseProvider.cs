using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// A provider that holds a save or a move of the base to its word: after Unavailable or a cancellation nothing of the call
// is in the store (ILatticePersistenceSession), which it reads over the connection of the standby.
internal sealed class UnchangedBaseProvider(ILatticePersistenceProvider store, Standby standby) : ILatticePersistenceProvider
{
    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken) =>
        new Session(await store.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken), standby);

    private sealed class Session(ILatticePersistenceSession inner, Standby standby) : PassingSession(inner)
    {
        public override ValueTask SaveBaseAsync(
            ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots, Action reportProgress,
            CancellationToken cancellationToken) =>
            CheckAsync(() => base.SaveBaseAsync(removedRootIds, roots, reportProgress, cancellationToken));

        public override ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken) =>
            CheckAsync(() => base.MoveBaseAsync(sequence, state, cancellationToken));

        private async ValueTask CheckAsync(Func<ValueTask> call)
        {
            var before = await standby.ReadBaseAsync();
            try
            {
                await call();
            }
            catch (Exception error)
            {
                // Whatever the answer: a transaction this call sent may still commit, and the check of the next call would
                // blame that one for it. So the sessions that could commit it end first.
                await standby.EndBaseSessionsAsync();
                if (error is OperationCanceledException or LatticeException { Error: LatticeErrorEnum.Unavailable })
                {
                    // A call that needs a new connection counts it first, in a transaction of its own. That one may have
                    // committed although its reply did not come in time.
                    var after = await standby.ReadBaseAsync();
                    Assert.True(after.Content == before.Content && after.Transactions - before.Transactions is 0 or 1,
                        $"A call that says that nothing changed left {after} where {before} was: {error}");
                }

                throw;
            }
        }
    }
}
