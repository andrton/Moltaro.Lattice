using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// A provider that passes everything to the store it is given and watches each commit and each save and move of the base
// that carries more bytes than the size given (WatchedCall). The session's reports of progress reach the engine as before.
internal sealed class WatchedProvider(ILatticePersistenceProvider store, long largerThan) : ILatticePersistenceProvider
{
    private readonly TaskCompletionSource<WatchedCall> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile WatchedCall? _last;

    private int _calls;

    // The first call watched, once it has begun.
    public Task<WatchedCall> First => _first.Task;

    // The call watched last, once it has begun.
    public WatchedCall? Last => _last;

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
        _last = call;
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
            return await EndingAsync(call, () => base.CommitAsync(expectedSequence, lastRootId, admissionState, decisions,
                Watched(call, reportProgress), cancellationToken));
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
            await EndingAsync(call, async () =>
            {
                await base.SaveBaseAsync(removedRootIds, roots, Watched(call, reportProgress), cancellationToken);
                return true;
            });
        }

        public override async ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken) =>
            await EndingAsync(provider.Watch(state.Length), async () =>
            {
                await base.MoveBaseAsync(sequence, state, cancellationToken);
                return true;
            });

        private static async ValueTask<T> EndingAsync<T>(WatchedCall? call, Func<ValueTask<T>> run)
        {
            try
            {
                var result = await run();
                call?.End(null);
                return result;
            }
            catch (Exception failure)
            {
                call?.End(failure);
                throw;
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
