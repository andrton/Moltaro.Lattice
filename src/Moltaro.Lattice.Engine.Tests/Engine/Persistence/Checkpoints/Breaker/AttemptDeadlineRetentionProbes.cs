using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes.UnlistedDeleteMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Breaker;

// The deadline of an attempt of a checkpoint on the store (SessionCall) is a timer on the checkpoint's clock, and the
// call has a source of cancellation whose token the store is given. Once the attempt has ended nothing holds them: the
// timer is disposed, so the clock holds no more timers than before, and the call and its source are garbage. The clock
// records each timer armed for the attempt timeout, which nothing else of a checkpoint arms, and the test store each
// token it is given, by weak reference.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class AttemptDeadlineRetentionProbes
{
    private const long Page = UnsavedChanges.PageIds;

    private const int Rounds = 40;

    // A due time that only the deadline of an attempt has.
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(37);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_many_checkpoints_no_timer_of_an_attempt_stays_on_the_clock_and_no_source_of_its_cancellation_is_reachable(bool controlled)
    {
        var controlledTime = controlled ? new ControlledTime() : null;
        var time = new RecordingTime(controlledTime ?? TimeProvider.System, Attempt);
        var provider = new ControlledProvider();
        var given = new List<WeakReference>();
        await using var master = await OpenAsync(provider, time);
        var liveBefore = controlledTime?.LiveTimers;
        Record(provider, given);

        await CheckpointsAsync(master, provider);

        Assert.True(time.Armed >= 2 * Rounds, $"Only {time.Armed} timers of an attempt were armed.");
        Assert.True(given.Count >= 2 * Rounds, $"The store was given only {given.Count} tokens.");
        Assert.Equal(0, time.Undisposed);
        Assert.Equal(liveBefore, controlledTime?.LiveTimers);

        // The last call gives its outcome on a thread of its own, and the test has gone on there, with that call below it on the
        // stack. After the yield that stack ends.
        await Task.Yield();
        await Eventually.HoldsAsync(
            () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                return time.Reachable() == 0 && given.All(source => !source.IsAlive);
            },
            () => $"{time.Reachable()} timers and calls and {given.Count(source => source.IsAlive)} sources of cancellation are still reachable.");
    }

    // A read of the journal with four entries, then rounds of a replace and a delete, each saved by a checkpoint: each
    // checkpoint makes at least a save of the root and the removal and a move of the base.
    private static async Task CheckpointsAsync(EngineDatabase master, ControlledProvider provider)
    {
        await FillThePageAsync(master, provider);
        using (FillTheBudget(master))
        {
            await DeleteEachAsync(master, provider, Page + 1, Page + 4);
        }

        Assert.NotNull(master.UnlistedSince);
        await master.CheckpointAsync().WaitAsync(Bound);
        Assert.Null(master.UnlistedSince);

        var pieces = master.Set<PieceSchema.Piece>();
        for (var round = 0; round < Rounds; round++)
        {
            var key = Page + 5 + round;
            await pieces.ReplaceAsync(PieceSchema.Of(key, 11)).AsTask().WaitAsync(Bound);
            await DeleteAsync(master, provider, key + Rounds, key + Rounds);
            await master.CheckpointAsync().WaitAsync(Bound);
        }
    }

    // Pieces 1 to Stored saved in the base, on a master of four segments whose checkpoints run on the clock given and
    // only when the test starts one.
    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider, TimeProvider time)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
            PersistenceAttemptTimeout = Attempt,
        }, new EngineTestInputs
        {
            Arena = new ArenaOptions { MemoryLimit = (4L * Segment) + (1024 * 1024), ReservedSegments = 0 },
            Allocator = new NativeAllocator(),
            DisableBackgroundMaintenance = true,
            CheckpointTime = time,
        });
        try
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            var batch = master.CreateWriteBatch();
            for (var key = 1L; key <= Stored; key++)
            {
                batch.Insert(PieceSchema.Of(key, 10));
            }

            await batch.CommitAsync().AsTask().WaitAsync(Bound);
            await master.CheckpointAsync().WaitAsync(Bound);
            return master;
        }
        catch
        {
            await master.DisposeAsync();
            throw;
        }
    }

    // Every call of the store records the source of the token it is given, by weak reference only.
    private static void Record(ControlledProvider provider, List<WeakReference> given)
    {
        provider.Reading = cancellationToken => Given(given, cancellationToken);
        provider.ReadingEntry = cancellationToken => Given(given, cancellationToken);
        provider.Saving = (_, cancellationToken) => Given(given, cancellationToken);
        provider.Moving = cancellationToken => Given(given, cancellationToken);
    }

    private static Task Given(List<WeakReference> given, CancellationToken cancellationToken)
    {
        var source = SourceOf(ref cancellationToken);
        Assert.NotNull(source);
        lock (given)
        {
            given.Add(new WeakReference(source));
        }

        return Task.CompletedTask;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_source")]
    private static extern ref CancellationTokenSource? SourceOf(ref CancellationToken token);

    // The clock given, which records each timer armed for the due time watched: by weak reference, the timer and the
    // state its callback is given, the source of cancellation it cancels; and whether it was disposed.
    private sealed class RecordingTime(TimeProvider inner, TimeSpan watched) : TimeProvider
    {
        private readonly Lock _gate = new();

        private readonly List<WeakReference> _armed = [];

        private int _undisposed;

        public int Armed
        {
            get
            {
                lock (_gate)
                {
                    return _armed.Count / 2;
                }
            }
        }

        public int Undisposed => Volatile.Read(ref _undisposed);

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public int Reachable()
        {
            lock (_gate)
            {
                return _armed.Count(armed => armed.IsAlive);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            if (dueTime != watched)
            {
                return timer;
            }

            var recorded = new RecordedTimer(this, timer);
            Interlocked.Increment(ref _undisposed);
            lock (_gate)
            {
                _armed.Add(new WeakReference(recorded));
                _armed.Add(new WeakReference(state));
            }

            return recorded;
        }

        private sealed class RecordedTimer(RecordingTime owner, ITimer inner) : ITimer
        {
            private int _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._undisposed);
                }

                inner.Dispose();
            }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._undisposed);
                }

                await inner.DisposeAsync();
            }
        }
    }
}
