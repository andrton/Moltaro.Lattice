using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.TestNode;

// Passes every call to another store, except that the one named by HangingMaster keeps the thread that makes it for ever.
internal sealed class HangingProvider(ILatticePersistenceProvider store, string call) : ILatticePersistenceProvider
{
    private readonly TaskCompletionSource _hangs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Completes once the call hangs.
    public Task Hangs => _hangs.Task;

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken)
    {
        HangAt(HangingMaster.Open);
        return new Session(await store.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken), this);
    }

    private void HangAt(string made)
    {
        if (made == call)
        {
            _hangs.TrySetResult();
            Thread.Sleep(Timeout.Infinite);
        }
    }

    private sealed class Session(ILatticePersistenceSession inner, HangingProvider provider) : PassingSession(inner)
    {
        public override ValueTask<ulong> CommitAsync(
            ulong expectedSequence, long lastRootId, ReadOnlyMemory<byte> admissionState,
            ReadOnlyMemory<LatticePersistenceDecision> decisions, Action reportProgress, CancellationToken cancellationToken)
        {
            // The first commit of an open has no decision of a write.
            if (!decisions.IsEmpty)
            {
                provider.HangAt(HangingMaster.Commit);
            }

            return base.CommitAsync(expectedSequence, lastRootId, admissionState, decisions, reportProgress, cancellationToken);
        }

        public override ValueTask SaveBaseAsync(
            ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots, Action reportProgress, CancellationToken cancellationToken)
        {
            provider.HangAt(HangingMaster.Save);
            return base.SaveBaseAsync(removedRootIds, roots, reportProgress, cancellationToken);
        }

        public override ValueTask CloseAsync(CancellationToken cancellationToken)
        {
            provider.HangAt(HangingMaster.Close);
            return base.CloseAsync(cancellationToken);
        }
    }
}
