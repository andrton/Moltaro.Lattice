using System.Collections.Concurrent;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Returning;

// A provider over another one that completes its tasks at the place given, and lets what waits for them go on there and then.
// A call of the engine made from inside such a completion waits for what only the end of the completion brings: it is noted
// after a while, and goes on.
internal sealed class ReturningProvider(ILatticePersistenceProvider store, ReturnPlaceEnum place, int seed) : ILatticePersistenceProvider
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private readonly Random _random = new(seed);
    private readonly ConcurrentQueue<string> _stuck = [];

    // The calls that would never have ended.
    public string[] Stuck => [.. _stuck];

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken)
    {
        var session = await store.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken);
        return place == ReturnPlaceEnum.OwnThread ? new OnOwnThread(session, this) : new UnderLock(session, this);
    }

    private TimeSpan Pause()
    {
        lock (_random)
        {
            return TimeSpan.FromMilliseconds(_random.Next(6));
        }
    }

    // With the way of the engine to the call, the nearest first.
    private void TellStuck(string call) => _stuck.Enqueue($"{call}\n{string.Join('\n', Environment.StackTrace.Split('\n')
        .Where(frame => frame.Contains("Moltaro", StringComparison.Ordinal)).Take(30))}");

    private static void Complete<T>(TaskCompletionSource<T> outcome, Func<Task<T>> make)
    {
        try
        {
            // The store below answers at once.
            outcome.TrySetResult(OwnThread.Wait(new ValueTask<T>(make())));
        }
        catch (Exception failure)
        {
            outcome.TrySetException(failure);
        }
    }

    // The calls that a master makes in the background and beside its close. What waits for them goes on inside their completion.
    private abstract class Returning(ILatticePersistenceSession inner) : PassingSession(inner)
    {
        public override async ValueTask SaveBaseAsync(ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots,
            Action reportProgress, CancellationToken cancellationToken) =>
            await MakeAsync(() => Counted(base.SaveBaseAsync(removedRootIds, roots, reportProgress, cancellationToken))).ConfigureAwait(false);

        public override async ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken) =>
            await MakeAsync(() => Counted(base.MoveBaseAsync(sequence, state, cancellationToken))).ConfigureAwait(false);

        public override ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken) =>
            new(MakeAsync(() => base.ConfirmLeadershipAsync(cancellationToken).AsTask()));

        protected abstract Task<T> MakeAsync<T>(Func<Task<T>> make);

        private static async Task<bool> Counted(ValueTask call)
        {
            await call.ConfigureAwait(false);
            return true;
        }
    }

    private sealed class OnOwnThread : Returning
    {
        private readonly ReturningProvider _provider;
        private readonly BlockingCollection<Action> _work = [];
        private readonly Thread _thread;

        public OnOwnThread(ILatticePersistenceSession inner, ReturningProvider provider)
            : base(inner)
        {
            _provider = provider;
            _thread = new Thread(Run) { IsBackground = true };
            _thread.Start();
        }

        public override ValueTask CloseAsync(CancellationToken cancellationToken)
        {
            _work.CompleteAdding();
            if (!_thread.Join(Patience))
            {
                _provider.TellStuck($"{nameof(CloseAsync)} waited for the end of the thread on which it was called.");
            }

            return base.CloseAsync(cancellationToken);
        }

        protected override Task<T> MakeAsync<T>(Func<Task<T>> make)
        {
            var outcome = new TaskCompletionSource<T>();
            _work.Add(() => Complete(outcome, make));
            return outcome.Task;
        }

        private void Run()
        {
            foreach (var work in _work.GetConsumingEnumerable())
            {
                work();
            }
        }
    }

    private sealed class UnderLock(ILatticePersistenceSession inner, ReturningProvider provider) : Returning(inner)
    {
        private readonly SemaphoreSlim _lock = new(1, 1);

        public override ValueTask CloseAsync(CancellationToken cancellationToken)
        {
            Enter(nameof(CloseAsync));
            return base.CloseAsync(cancellationToken);
        }

        protected override Task<T> MakeAsync<T>(Func<Task<T>> make)
        {
            Enter("A call");
            var outcome = new TaskCompletionSource<T>();
            _ = Task.Run(async () =>
            {
                await Task.Delay(provider.Pause());
                await _lock.WaitAsync();
                Complete(outcome, make);
                _lock.Release();
            });
            return outcome.Task;
        }

        private void Enter(string call)
        {
            if (_lock.Wait(Patience))
            {
                _lock.Release();
            }
            else
            {
                provider.TellStuck($"{call} waited for the lock inside whose completion it was made.");
            }
        }
    }
}
