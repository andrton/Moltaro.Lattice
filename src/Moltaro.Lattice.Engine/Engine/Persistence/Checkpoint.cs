using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Writes;

namespace Moltaro.Lattice.Engine.Persistence;

// The checkpoint of a Durable master: it saves every root changed since the position of the base and moves
// the position (docs/design/checkpoint-and-load.md, "Checkpoint"). The fuzzy checkpoint of ARIES: a root is a
// page, the sequence of its last mutation the page LSN.
//
// 1. Under the lock of the writes it takes the published sequence P, the state of the base at P (BaseState),
//    the slot fence and what the base is missing (Writes.UnsavedChanges).
// 2. Outside the lock it copies, under the protection of reads, the root of each slot below the fence whose
//    last mutation is past the position of the base, and saves them in bounded saves. An image newer than P
//    is allowed. Each save pauses the next as long as it took, so that journal commits are not starved.
// 3. Under the lock again it takes the stored root IDs of the roots deleted since the base, and the new slot
//    fence; it copies the slots between the two fences, which writes since P filled, and removes the rows of
//    those IDs. Rows are removed by root ID, so that a slot reused for another key leaves no row behind.
// 4. It moves the position to P only after the last save, and only then forgets the IDs it removed. A
//    checkpoint that ends before leaves rows newer than the old position, which recovery replays over by its
//    rule (DurableRecovery), and loses nothing it has to save: what it took is missing again.
//
// One checkpoint runs at a time (_running). The worker (RunWorkerAsync) starts one when the journal after
// the base reaches its size or the oldest change missing from it its age, and again after a failure; it
// ends at the close, which waits for it before it frees the arena and closes the session. A checkpoint the
// close finds running goes on without its pauses, and then the close saves what the base is still missing,
// as the shutdown checkpoint of PostgreSQL does (SaveAtCloseAsync).
internal sealed class Checkpoint
{
    // The most roots of one save (CheckpointBatch says why it is bounded).
    private const int BatchRoots = 1024;

    // The most removed IDs of one save: 128 KiB of parameter.
    private const int RemovalsPerSave = 16 * 1024;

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

    // Cancelled once the checkpoint running is to make no more pauses: at the close. Set under _running.
    private CancellationToken _hurry;

    // Whether a checkpoint failed after the close began; the close then saves nothing more.
    private bool _failedAtClose;

    // The position of the base. Changed only by a checkpoint, under the lock of the writes.
    private ulong _position;

    // For the measurement program: the slots of the root table the last checkpoint that moved the base scanned
    // for changed roots. Changed with the position.
    public int ScannedSlots { get; private set; }

    // For the measurement program: the position of the base, read without the lock.
    public ulong Position => Volatile.Read(ref _position);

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
        _batchRoots = batchRoots ?? BatchRoots;
        _beforeCopy = beforeCopy;
        _beforeRemovals = beforeRemovals;
        _position = session.HeadAtOpen.BaseSequence;
    }

    // Starts a checkpoint whenever one is due, until the token, the close of the instance, ends it or the
    // instance faults. A failed checkpoint never faults the instance: it is started again after a pause. A
    // checkpoint the close finds running goes on to its end without its pauses (SaveAtCloseAsync).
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
                    await Task.Delay(retry, unsaved.Time, closing).ConfigureAwait(false);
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
                await RunAsync(CancellationToken.None, closing).ConfigureAwait(false);
                retry = TimeSpan.Zero;
            }
            catch (Exception)
            {
                // The checkpoint gave back what it took; the base is as it was, and saved again later.
                _failedAtClose = closing.IsCancellationRequested;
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
            await RunAsync(CancellationToken.None, new CancellationToken(canceled: true)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // As a failed checkpoint of the worker: the base stays where it was.
        }
    }

    // For the tests of the engine and the worker: one checkpoint (see the class). Once hurry is cancelled the
    // checkpoint makes no more pauses between its saves.
    public async Task<CheckpointResult> RunAsync(CancellationToken cancellationToken, CancellationToken hurry = default)
    {
        await _running.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _hurry = hurry;
            return await CheckpointAsync(cancellationToken).ConfigureAwait(false);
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

    private async Task<CheckpointResult> CheckpointAsync(CancellationToken cancellationToken)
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

            taken = _store.Unsaved.Take();
            state = BaseState.Write(_session.Catalog.Span, position, _store.LastRootId, _parts.Arena.Counters.LiveBytes,
                _parts.Arena.Texts.Count, _parts.Tables.InSchemaOrder);
            fence = _parts.Roots.SlotExtent;
        }

        var budget = _parts.Arena.Budget;
        var batch = new CheckpointBatch(budget, _batchRoots);
        try
        {
            if (_beforeCopy is not null)
            {
                await _beforeCopy(cancellationToken).ConfigureAwait(false);
            }

            await CopyAsync(batch, 0, fence, cancellationToken).ConfigureAwait(false);
            if (_beforeRemovals is not null)
            {
                await _beforeRemovals(cancellationToken).ConfigureAwait(false);
            }

            int removed;
            int nextFence;
            List<ReadOnlyMemory<long>> removals;
            lock (_parts.Writes)
            {
                removed = _store.Unsaved.Count;
                removals = _store.Unsaved.Oldest(removed);
                nextFence = _parts.Roots.SlotExtent;
            }

            await CopyAsync(batch, fence, nextFence, cancellationToken).ConfigureAwait(false);

            // A root copied and then deleted before the removals were taken goes with its own removal.
            batch.LeaveOut(removals);
            await RemoveAsync(batch, removals, removed, cancellationToken).ConfigureAwait(false);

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

            return new CheckpointResult(position, batch.Saves, batch.Roots, removed);
        }
        catch
        {
            lock (_parts.Writes)
            {
                _store.Unsaved.GiveBack(taken);
            }

            throw;
        }
        finally
        {
            batch.Dispose();
        }
    }

    // Copies every root of the slots given changed since the base, and saves each full batch.
    private async Task CopyAsync(CheckpointBatch batch, int from, int to, CancellationToken cancellationToken)
    {
        for (var slot = from; slot < to; slot++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryCopy((uint)slot, batch, cancellationToken) && batch.IsFull)
            {
                await SaveBatchAsync(batch, ReadOnlyMemory<long>.Empty, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // Saves what the batch holds with the removals, in saves of RemovalsPerSave IDs at most.
    private async Task RemoveAsync(CheckpointBatch batch, List<ReadOnlyMemory<long>> removals, int count,
        CancellationToken cancellationToken)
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

                await SaveBatchAsync(batch, chunk.AsMemory(0, filled), cancellationToken).ConfigureAwait(false);
            }
            while (piece < removals.Count);
        }
        finally
        {
            batch.Budget.Release(chunk);
        }
    }

    // One save of the provider, then a pause as long as it took, unless the close hurries the checkpoint.
    private async Task SaveBatchAsync(CheckpointBatch batch, ReadOnlyMemory<long> removals, CancellationToken cancellationToken)
    {
        var time = _store.Unsaved.Time;
        var started = time.GetTimestamp();
        using (var deadline = Deadline(cancellationToken))
        {
            await _session.SaveBaseAsync(removals, batch.Take(), deadline.Token).ConfigureAwait(false);
        }

        batch.Saved();
        var took = time.GetElapsedTime(started);
        if (took <= TimeSpan.Zero || _hurry.IsCancellationRequested)
        {
            return;
        }

        using var pause = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _hurry);
        try
        {
            await Task.Delay(took, time, pause.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The close ended the pause.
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

    private CancellationTokenSource Deadline(CancellationToken cancellationToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        return deadline;
    }
}
