using System.Buffers;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// A provider that passes everything to the store it is given and watches each commit and save of the base that
// carries more bytes than the size given (WatchedCall). The session's reports of progress reach the engine as before.
internal sealed class WatchedProvider(ILatticePersistenceProvider store, long largerThan) : ILatticePersistenceProvider
{
    private readonly TaskCompletionSource<WatchedCall> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The first call watched, once it has begun.
    public Task<WatchedCall> First => _first.Task;

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken) =>
        new Session(await store.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken), this);

    private WatchedCall? Watch(long bytes)
    {
        if (bytes <= largerThan)
        {
            return null;
        }

        var call = new WatchedCall();
        _first.TrySetResult(call);
        return call;
    }

    private sealed class Session(ILatticePersistenceSession inner, WatchedProvider provider) : ILatticePersistenceSession
    {
        public ReadOnlyMemory<byte> Catalog => inner.Catalog;

        public LatticePersistenceHead HeadAtOpen => inner.HeadAtOpen;

        public async ValueTask<ulong> CommitAsync(
            ulong expectedSequence, long lastRootId, ReadOnlyMemory<byte> admissionState,
            ReadOnlyMemory<LatticePersistenceDecision> decisions, Action reportProgress, CancellationToken cancellationToken)
        {
            var bytes = 0L;
            foreach (var decision in decisions.Span)
            {
                bytes += decision.Effects?.Length ?? 0;
            }

            var call = provider.Watch(bytes);
            try
            {
                return await inner.CommitAsync(expectedSequence, lastRootId, admissionState, decisions,
                    Watched(call, reportProgress), cancellationToken);
            }
            finally
            {
                call?.End();
            }
        }

        public async ValueTask SaveBaseAsync(
            ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots, Action reportProgress,
            CancellationToken cancellationToken)
        {
            var bytes = 0L;
            foreach (var root in roots.Span)
            {
                bytes += root.Image.Length;
            }

            var call = provider.Watch(bytes);
            try
            {
                await inner.SaveBaseAsync(removedRootIds, roots, Watched(call, reportProgress), cancellationToken);
            }
            finally
            {
                call?.End();
            }
        }

        public ValueTask<LatticePersistenceReceipt?> FindReceiptAsync(
            LatticeOperationId operationId, CancellationToken cancellationToken) =>
            inner.FindReceiptAsync(operationId, cancellationToken);

        public IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
            ulong afterSequence, ulong throughSequence, CancellationToken cancellationToken) =>
            inner.ReadJournalAsync(afterSequence, throughSequence, cancellationToken);

        public IAsyncEnumerable<ReadOnlySequence<byte>> ReadBaseAsync(CancellationToken cancellationToken) =>
            inner.ReadBaseAsync(cancellationToken);

        public ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken) =>
            inner.MoveBaseAsync(sequence, state, cancellationToken);

        public ValueTask<int> RemoveReceiptsAsync(long throughGeneration, int limit, CancellationToken cancellationToken) =>
            inner.RemoveReceiptsAsync(throughGeneration, limit, cancellationToken);

        public ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken) =>
            inner.ConfirmLeadershipAsync(cancellationToken);

        public ValueTask CloseAsync(CancellationToken cancellationToken) => inner.CloseAsync(cancellationToken);

        private static Action Watched(WatchedCall? call, Action reportProgress) =>
            call is null
                ? reportProgress
                : () =>
                {
                    call.Report();
                    reportProgress();
                };
    }
}
