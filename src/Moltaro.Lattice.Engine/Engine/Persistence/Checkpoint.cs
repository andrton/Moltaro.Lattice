using System.Buffers;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Engine.Writes.Journaling;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Persistence;

// The checkpoint of a Durable master: it saves every root changed since the position of the base in bounded
// saves and then moves the position, in the steps of docs/design/checkpoint-and-load.md, "Checkpoint". What
// it takes from the writes, and the position, it takes and changes under the lock of the writes; it copies
// roots under the protection of reads. One checkpoint runs at a time (_running), started by the worker
// (RunWorkerAsync), the close (SaveAtCloseAsync) or a test.
internal sealed class Checkpoint
{
    // The most removed IDs of one save: 128 KiB of parameter.
    private const int RemovalsPerSave = 16 * 1024;

    // The positions of the journal one read of the deletes left unlisted spans. With one delete in each entry, its
    // IDs fill one page of the record of deletes (UnsavedChanges), the memory the record could not give them.
    private const int PositionsPerRead = UnsavedChanges.PageIds;

    // The pause after a failed checkpoint, doubled after each failure in a row up to the age of the trigger.
    private static readonly TimeSpan FirstRetry = TimeSpan.FromMilliseconds(100);

    private readonly ILatticePersistenceSession _session;

    private readonly DatabaseParts _parts;

    private readonly ReadEpochs _epochs;

    private readonly DurableStore _store;

    private readonly int _batchRoots;

    private readonly TimeSpan _age;

    private readonly TimeSpan _timeout;

    private readonly Func<CancellationToken, Task>? _beforeCopy;

    private readonly Func<CancellationToken, Task>? _beforeRemovals;

    private readonly SemaphoreSlim _running = new(1, 1);

    // Cancelled after a fault: the checkpoint in progress ends at its next step (StopAsync).
    private readonly CancellationTokenSource _stop = new();

    // Whether a checkpoint failed after the close began; the close then saves nothing more.
    private bool _failedAtClose;

    // The position of the base. Changed only by a checkpoint, under the lock of the writes.
    private ulong _position;

    // For the measurement program: the slots of the root table the last checkpoint that moved the base scanned
    // for changed roots. Changed with the position.
    public int ScannedSlots { get; private set; }

    // For the measurement program: the position of the base, read without the lock.
    public ulong Position => Volatile.Read(ref _position);

    // For the tests of the engine: the changes since the base that the checkpoint saves.
    public UnsavedChanges Unsaved => _store.Unsaved;

    // The checkpoints the worker started that failed in a row since the last that succeeded, for the local
    // status. Written by the worker only.
    public int Failures => _failures;

    private volatile int _failures;

    public Checkpoint(ILatticePersistenceSession session, DatabaseParts parts, ReadEpochs epochs, DurableStore store,
        TimeSpan age, TimeSpan timeout, int? batchRoots, Func<CancellationToken, Task>? beforeCopy,
        Func<CancellationToken, Task>? beforeRemovals)
    {
        _session = session;
        _parts = parts;
        _epochs = epochs;
        _store = store;
        _age = age;
        _timeout = timeout;
        _batchRoots = batchRoots ?? CheckpointBatch.MostRoots;
        _beforeCopy = beforeCopy;
        _beforeRemovals = beforeRemovals;
        _position = session.HeadAtOpen.BaseSequence;
    }

    // Starts a checkpoint whenever one is due, until the token, the close of the instance, ends it or the
    // instance faults. A failed checkpoint never faults the instance: it is started again after a pause, and the
    // failures in a row show in the local status (Failures). A checkpoint the close finds running goes on to its
    // end without its pauses (SaveAtCloseAsync). The close waits for the worker before it frees the arena and
    // closes the session.
    public async Task RunWorkerAsync(CancellationToken closing)
    {
        var unsaved = _store.Unsaved;
        var retry = TimeSpan.Zero;
        while (!closing.IsCancellationRequested && !_epochs.Lifecycle.Read().IsFaulted)
        {
            try
            {
                TimeSpan? due;
                lock (_parts.Writes)
                {
                    due = unsaved.Due(_age);
                }

                if (retry > TimeSpan.Zero)
                {
                    await Task.Delay(PositionClock.TimerDelay(retry), unsaved.Time, closing).ConfigureAwait(false);
                }
                else if (due != TimeSpan.Zero)
                {
                    await WaitAsync(unsaved, due, closing).ConfigureAwait(false);
                    continue;
                }
            }
            catch (OperationCanceledException) when (closing.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await RunAsync(closing, _stop.Token).ConfigureAwait(false);
                retry = TimeSpan.Zero;
                _failures = 0;
            }
            catch (Exception)
            {
                // The checkpoint gave back what it took; the base is as it was, and saved again later.
                _failedAtClose = closing.IsCancellationRequested;
                _failures++;
                var doubled = retry == TimeSpan.Zero ? FirstRetry : retry * 2;
                retry = doubled < _age ? doubled : _age;
            }
        }
    }

    // The shutdown checkpoint of PostgreSQL: at a graceful close, once the worker has ended and no write and no
    // maintenance runs any more, saves what the base is still missing, without pauses, so that the next open
    // replays no journal. Not after a checkpoint that failed during the close, so that a store that fails costs
    // the close one attempt. A failure loses nothing: the journal after the old position stays, and the close
    // does not fail for it.
    public async Task SaveAtCloseAsync()
    {
        if (_failedAtClose)
        {
            return;
        }

        try
        {
            await RunAsync(new CancellationToken(canceled: true), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // As a failed checkpoint of the worker: the base stays where it was.
        }
    }

    // After a fault: ends the checkpoint in progress and returns once it has ended. None starts after the fault
    // (CheckpointAsync), so the checkpoint calls the session no more.
    public async Task StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _running.WaitAsync().ConfigureAwait(false);
        _running.Release();
    }

    // For the tests of the engine and the worker: one checkpoint (see the class), on its schedule until hurry is
    // cancelled and without pauses from then on; a checkpoint of a test passes it cancelled, as the CHECKPOINT
    // command of PostgreSQL runs at once.
    public async Task<CheckpointResult> RunAsync(CancellationToken hurry, CancellationToken cancellationToken)
    {
        await _running.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CheckpointAsync(hurry, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _running.Release();
        }
    }

    // Until a change wakes the worker, or until the change it was woken for reaches its age.
    private static async Task WaitAsync(UnsavedChanges unsaved, TimeSpan? due, CancellationToken closing)
    {
        if (due is not { } delay)
        {
            await unsaved.Signal.WaitAsync(closing).ConfigureAwait(false);
            return;
        }

        using var timer = new CancellationTokenSource(delay, unsaved.Time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(closing, timer.Token);
        try
        {
            await unsaved.Signal.WaitAsync(either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!closing.IsCancellationRequested)
        {
            // The change reached its age.
        }
    }

    private async Task<CheckpointResult> CheckpointAsync(CancellationToken hurry, CancellationToken cancellationToken)
    {
        ulong position;
        byte[] state;
        int fence;
        (long Bytes, long? Since, bool DueAtOnce) taken;
        lock (_parts.Writes)
        {
            if (_epochs.Lifecycle.Read().IsFaulted)
            {
                throw InstanceLifecycle.FaultedRefusal();
            }

            position = _parts.Clock.Sequence;
            if (position == _position)
            {
                return new CheckpointResult(position, 0, 0, 0);
            }

            state = BaseState.Write(_session.Catalog.Span, position, _store.LastRootId, _parts.Arena.Counters.LiveBytes,
                _parts.Arena.Texts.Count, _parts.Tables.InSchemaOrder);
            fence = _parts.Roots.SlotExtent;

            // Last, so that every step that can fail after it gives it back.
            taken = _store.Unsaved.Take();
        }

        CheckpointBatch? batch = null;
        ulong? unlisted = null;
        var saved = false;
        try
        {
            batch = new CheckpointBatch(_parts.Arena.Budget, _batchRoots);
            var schedule = new CheckpointSchedule(_store.Unsaved, _age, hurry);
            if (_beforeCopy is not null)
            {
                await _beforeCopy(cancellationToken).ConfigureAwait(false);
            }

            await CopyAsync(batch, 0, fence, schedule, cancellationToken).ConfigureAwait(false);
            schedule.Done = 1;
            if (_beforeRemovals is not null)
            {
                await _beforeRemovals(cancellationToken).ConfigureAwait(false);
            }

            int removed;
            int nextFence;
            ulong through;
            List<ReadOnlyMemory<long>> removals;
            lock (_parts.Writes)
            {
                removed = _store.Unsaved.Count;
                removals = _store.Unsaved.Oldest(removed);
                nextFence = _parts.Roots.SlotExtent;
                through = _parts.Clock.Sequence;
                unlisted = _store.Unsaved.TakeUnlisted();
            }

            var readCount = 0;
            if (unlisted is { } since)
            {
                readCount = await RemoveUnlistedAsync(batch, since, through, schedule, cancellationToken).ConfigureAwait(false);
            }

            await CopyAsync(batch, fence, nextFence, schedule, cancellationToken).ConfigureAwait(false);

            // A root copied and then deleted before the removals were taken goes with its own removal.
            batch.LeaveOut(removals);
            await RemoveAsync(batch, removals, removed, schedule, cancellationToken).ConfigureAwait(false);
            saved = true;

            using (var deadline = Deadline(cancellationToken))
            {
                await _session.MoveBaseAsync(position, state, deadline.Token).ConfigureAwait(false);
            }

            lock (_parts.Writes)
            {
                _store.Unsaved.Forget(removed);
                _position = position;
                ScannedSlots = nextFence;
            }

            return new CheckpointResult(position, batch.Saves, batch.Roots, removed + readCount);
        }
        catch
        {
            // Once the last save committed, every removal read from the journal is in the base.
            lock (_parts.Writes)
            {
                _store.Unsaved.GiveBack(taken);
                if (!saved)
                {
                    _store.Unsaved.GiveBackUnlisted(unlisted);
                }
            }

            throw;
        }
        finally
        {
            batch?.Dispose();
        }
    }

    // Removes the rows of the deletes in the journal from the position given through the other, read PositionsPerRead
    // positions at a time and saved before the next read begins: a provider may read the journal and save the base on
    // one connection. The deadline of a read detects a stall, so each entry arms it again. The roots of the batch wait,
    // so that no save stores a row this checkpoint removes. An entry that does not open or lies past the interval
    // fails the checkpoint. Returns the IDs read.
    private async Task<int> RemoveUnlistedAsync(CheckpointBatch batch, ulong since, ulong through,
        CheckpointSchedule schedule, CancellationToken cancellationToken)
    {
        long[] ids = [];
        var total = 0;
        try
        {
            for (var after = since - 1; after < through;)
            {
                var last = through - after > PositionsPerRead ? after + PositionsPerRead : through;
                var count = 0;
                var next = after + 1;
                using (var deadline = Deadline(cancellationToken))
                {
                    await foreach (var entry in _session.ReadJournalAsync(after, last, deadline.Token).ConfigureAwait(false))
                    {
                        if (entry.Sequence != next || next > last || !Journal.TryOpen(entry, _parts.Schema.Version, out var effects, out var effectCount))
                        {
                            throw DurableRecovery.Damaged();
                        }

                        AddDeletes(batch.Budget, effects, effectCount, ref ids, ref count);
                        next++;
                        deadline.Restart();
                    }
                }

                if (next != last + 1)
                {
                    throw DurableRecovery.Damaged();
                }

                batch.LeaveOut([ids.AsMemory(0, count)]);
                for (var offset = 0; offset < count; offset += RemovalsPerSave)
                {
                    var removals = ids.AsMemory(offset, Math.Min(RemovalsPerSave, count - offset));
                    await SaveAsync(batch, removals, withRoots: false, schedule, cancellationToken).ConfigureAwait(false);
                }

                total += count;
                after = last;
            }

            return total;
        }
        finally
        {
            batch.Budget.Release(ids);
        }
    }

    private static void AddDeletes(MemoryBudget budget, ReadOnlySequence<byte> effects, int effectCount, ref long[] ids,
        ref int count)
    {
        var input = new SequenceReader<byte>(effects);
        for (var index = 0; index < effectCount; index++)
        {
            if (!Journal.TryReadEffect(ref input, out var effect))
            {
                throw DurableRecovery.Damaged();
            }

            if (effect.Kind == ChangeKindEnum.Delete)
            {
                if (count == ids.Length)
                {
                    budget.Grow(ref ids, Math.Max(16, 2 * ids.Length));
                }

                ids[count++] = effect.RootId;
            }
        }
    }

    // Copies every root of the slots given changed since the base, and saves each full batch. The share of
    // the slots scanned is the share of its work the checkpoint has done.
    private async Task CopyAsync(CheckpointBatch batch, int from, int to, CheckpointSchedule schedule,
        CancellationToken cancellationToken)
    {
        for (var slot = from; slot < to; slot++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryCopy((uint)slot, batch, cancellationToken) && batch.IsFull)
            {
                schedule.Done = Math.Max(schedule.Done, (double)slot / to);
                await SaveAsync(batch, ReadOnlyMemory<long>.Empty, withRoots: true, schedule, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // Saves what the batch holds with the removals, in saves of RemovalsPerSave IDs at most.
    private async Task RemoveAsync(CheckpointBatch batch, List<ReadOnlyMemory<long>> removals, int count,
        CheckpointSchedule schedule, CancellationToken cancellationToken)
    {
        var chunk = count == 0 ? [] : batch.Budget.Allocate<long>(Math.Min(count, RemovalsPerSave));
        try
        {
            var piece = 0;
            var offset = 0;
            do
            {
                var filled = 0;
                while (filled < chunk.Length && piece < removals.Count)
                {
                    var source = removals[piece].Span[offset..];
                    var length = Math.Min(source.Length, chunk.Length - filled);
                    source[..length].CopyTo(chunk.AsSpan(filled));
                    filled += length;
                    offset += length;
                    if (offset == removals[piece].Length)
                    {
                        piece++;
                        offset = 0;
                    }
                }

                if (filled == 0 && batch.Count == 0)
                {
                    return;
                }

                await SaveAsync(batch, chunk.AsMemory(0, filled), withRoots: true, schedule, cancellationToken).ConfigureAwait(false);
            }
            while (piece < removals.Count);
        }
        finally
        {
            batch.Budget.Release(chunk);
        }
    }

    // One save of the provider, with the roots the batch holds or without them, after a pause while the checkpoint
    // is ahead of its schedule if it saved before.
    private async Task SaveAsync(CheckpointBatch batch, ReadOnlyMemory<long> removals, bool withRoots,
        CheckpointSchedule schedule, CancellationToken cancellationToken)
    {
        if (batch.Saves != 0)
        {
            await schedule.PauseWhileOnScheduleAsync(cancellationToken).ConfigureAwait(false);
        }

        using (var deadline = Deadline(cancellationToken))
        {
            var roots = withRoots ? batch.Take() : ReadOnlyMemory<LatticeSavedRoot>.Empty;
            await _session.SaveBaseAsync(removals, roots, DurableStore.Progressed, deadline.Token).ConfigureAwait(false);
        }

        if (withRoots)
        {
            batch.Saved();
        }
        else
        {
            batch.SavedRemovals();
        }
    }

    // Under the protection of reads: the root of the slot into the batch when it is live and changed since
    // the base; false when it is not.
    private bool TryCopy(uint slot, CheckpointBatch batch, CancellationToken cancellationToken)
    {
        ref var entry = ref _parts.Roots.EntryOfSlot(slot);

        // Every publication up to the position of this checkpoint was made before its first lock, so a stamp
        // read here is at least the one it published; a later change is replayed over the base.
        var stamp = entry.AcquireLastMutation();
        if (stamp != EntityTable.MutationInProgress && stamp <= _position)
        {
            return false;
        }

        var protection = _epochs.EnterForCheckpoint(cancellationToken);
        try
        {
            if (!EntityTable.TryTakeLive(ref entry, _epochs, _parts.Clock, cancellationToken, out var root, out var lastMutation, out var member) ||
                lastMutation <= _position)
            {
                return false;
            }

            // The type and the stored root ID of a lifetime found live, which stays that lifetime while the
            // protection is held.
            var table = _parts.Tables.Stored(entry.TypeId);
            batch.Add(table, entry.StoredRootId, lastMutation, member, root, _parts.Arena);
        }
        finally
        {
            _epochs.Exit(protection);
        }

        batch.Seal();
        return true;
    }

    private AttemptDeadline Deadline(CancellationToken cancellationToken) =>
        new(_timeout, _store.Unsaved.Time, cancellationToken);

    // The deadline of one attempt on the store, on the checkpoint's clock (EngineTestInputs.CheckpointTime), which
    // the caller's token ends too. Restart arms it again for the whole timeout.
    private sealed class AttemptDeadline : IDisposable
    {
        private readonly TimeSpan _timeout;

        private readonly CancellationTokenSource _timer;

        private readonly CancellationTokenSource _either;

        public AttemptDeadline(TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
        {
            _timeout = timeout;
            _timer = new CancellationTokenSource(timeout, time);
            _either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timer.Token);
        }

        public CancellationToken Token => _either.Token;

        public void Restart() => _timer.CancelAfter(_timeout);

        public void Dispose()
        {
            _either.Dispose();
            _timer.Dispose();
        }
    }
}
