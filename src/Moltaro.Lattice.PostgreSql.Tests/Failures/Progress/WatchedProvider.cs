using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// A provider that passes everything to the store it is given and watches each commit and save of the base that
// carries more bytes than the size given (WatchedCall). The session's reports of progress reach the engine as before.
internal sealed class WatchedProvider(ILatticePersistenceProvider store, long largerThan) : ILatticePersistenceProvider
{
    private readonly TaskCompletionSource<WatchedCall> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _calls;

    // The first call watched, once it has begun.
    public Task<WatchedCall> First => _first.Task;

    // The calls watched so far.
    public int Calls => Volatile.Read(ref _calls);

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
        Interlocked.Increment(ref _calls);
        _first.TrySetResult(call);
        return call;
    }

    private sealed class Session(ILatticePersistenceSession inner, WatchedProvider provider) : PassingSession(inner)
    {
        public override async ValueTask<ulong> CommitAsync(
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
                return await base.CommitAsync(expectedSequence, lastRootId, admissionState, decisions,
                    Watched(call, reportProgress), cancellationToken);
            }
            finally
            {
                call?.End();
            }
        }

        public override async ValueTask SaveBaseAsync(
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
                await base.SaveBaseAsync(removedRootIds, roots, Watched(call, reportProgress), cancellationToken);
            }
            finally
            {
                call?.End();
            }
        }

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
