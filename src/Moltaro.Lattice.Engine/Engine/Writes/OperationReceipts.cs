using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// The MemoryOnly master's admission and result table (docs/design/operation-retry-protocol.md, "MemoryOnly").
// Writes protects every transition, retirement included; waits and callbacks run outside it. Slots may move, so a
// write keeps its ID. Placement links order reclamation, which needs expiry and the close of the generation.
// A receipt whose page the budget refuses waits in _unplaced until its write's first try places it (TryPlace;
// docs/design/write-path.md, "The refusal").
internal sealed class OperationReceipts
{
    // The generations First and later of one retention, until the next range: generation g starts Period after g - 1,
    // and keeps the retention it began with (AdmissionState keeps the same for a Durable master).
    private readonly record struct Range(long First, long Start, long Retention)
    {
        public long StartOf(long generation) => Start + ((generation - First) * WriteCoordinator.GenerationDuration.Ticks);
    }

    private const int PageSize = 128;
    private readonly Lock _writes;
    private readonly InstanceLifecycle _lifecycle;
    private readonly MemoryBudget _budget;
    private readonly ulong _history;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private readonly LinkedList<TaskCompletionSource> _waiting = [];
    private readonly List<OperationReceipt> _unplaced = [];
    private volatile TaskCompletionSource? _wake;
    private OperationReceipt[][] _pages;
    private int[] _buckets;
    private int _pageCount;
    private int _count;
    private int _reserved;
    private int _oldest;
    private int _newest;
    private long _floor;
    private long _generation = 1;
    private long _firstGeneration = 1;
    private long _generationStart;

    // The ranges of the generations whose window has not ended, oldest first; the last is the current one.
    private readonly List<Range> _ranges = [];

    public OperationReceipts(Lock writes, InstanceLifecycle lifecycle, MemoryBudget budget, ulong history,
        TimeProvider time, LatticeDatabaseOptions options)
    {
        _writes = writes;
        _lifecycle = lifecycle;
        _budget = budget;
        _history = history;
        _time = time;
        _timeout = options.OperationAdmissionTimeout;
        _generationStart = _floor = time.GetUtcNow().UtcTicks;
        _ranges.Add(new Range(1, _generationStart, options.OperationRetention.Ticks));
        _pages = budget.Allocate<OperationReceipt[]>(1);
        _buckets = budget.Allocate<int>(PageSize);
        AddPage();
    }

    // The generation of a new operation ID; a write advances it when it is due.
    public long Generation
    {
        get
        {
            if (IsCurrent())
            {
                return Volatile.Read(ref _generation);
            }

            lock (_writes)
            {
                AdvanceTime();
                return _generation;
            }
        }
    }

    // The generation a sender gives its child. It advances a due generation only when no write holds the lock
    // of the writes, and gives the one advanced last otherwise, which the sender tries again soon (IsAdvertised), so
    // that no send waits for a write (docs/design/operation-retry-protocol.md, "Expiry, cleanup and crash ordering").
    public long AdvertisedGeneration
    {
        get
        {
            if (IsCurrent() || !_writes.TryEnter())
            {
                return Volatile.Read(ref _generation);
            }

            try
            {
                AdvanceTime();
                return _generation;
            }
            finally
            {
                _writes.Exit();
            }
        }
    }

    // Whether the generation a sender gave its child is the current one and not due. The start is read first: an
    // advance writes the generation before the start, so the generation read after a new start is the new one.
    public bool IsAdvertised(long generation)
    {
        var start = Volatile.Read(ref _generationStart);

        return generation == Volatile.Read(ref _generation) && IsCurrent(start);
    }

    private bool IsCurrent() => IsCurrent(Volatile.Read(ref _generationStart));

    private bool IsCurrent(long start) => _time.GetUtcNow().UtcTicks - start < WriteCoordinator.GenerationDuration.Ticks;

    public void ChangeRetention(TimeSpan retention)
    {
        AdvanceTime();
        Volatile.Write(ref _generation, _generation + 1);
        _firstGeneration = _generation;
        Volatile.Write(ref _generationStart, _floor);
        _ranges.Add(new Range(_generation, _floor, retention.Ticks));
        Wake();
    }

    private void AdvanceTime()
    {
        _floor = Math.Max(_floor, _time.GetUtcNow().UtcTicks);
        var period = WriteCoordinator.GenerationDuration.Ticks;
        var periods = (_floor - _generationStart) / period;
        if (periods > 0)
        {
            Volatile.Write(ref _generation, _generation + periods);
            _firstGeneration = _generation - 1;
            Volatile.Write(ref _generationStart, _generationStart + periods * period);
        }
    }

    private bool Open(long generation) => generation >= _firstGeneration && generation <= _generation;

    // The range of a generation this master has issued and whose window has not ended; -1 otherwise.
    private int RangeOf(long generation)
    {
        if (generation <= _generation)
        {
            for (var index = _ranges.Count - 1; index >= 0; index--)
            {
                if (generation >= _ranges[index].First)
                {
                    return index;
                }
            }
        }

        return -1;
    }

    // Whether an ID of the generation without a receipt may start: its generation is open, or the window it began with,
    // counted from its start, has not ended. Every receipt of it expires no earlier, so until then an absent receipt
    // proves that the ID never executed (docs/design/operation-retry-protocol.md, "Expiry, cleanup and crash ordering").
    private bool Accepts(long generation, int range) =>
        range >= 0 && (generation >= _firstGeneration || _floor < _ranges[range].StartOf(generation) + _ranges[range].Retention);

    private bool Accepts(long generation) => Accepts(generation, RangeOf(generation));

    // Under Writes: the ranges whose every generation is past its window go, the current one stays.
    private void DropEndedRanges()
    {
        while (_ranges.Count > 1 && _floor >= _ranges[0].StartOf(_ranges[1].First - 1) + _ranges[0].Retention)
        {
            _ranges.RemoveAt(0);
        }
    }

    public LatticeOperationStatus Status(LatticeOperationId id)
    {
        OperationAnswer answer;
        lock (_writes)
        {
            _lifecycle.Read().ThrowIfNotReady();
            AdvanceTime();
            var slot = Find(id);
            if (slot == 0)
            {
                return new LatticeOperationStatus(Accepts(id.Generation) ? LatticeOperationStateEnum.Unknown : LatticeOperationStateEnum.Expired);
            }

            // An active attempt never expires before its outcome.
            ref var receipt = ref Receipt(slot);
            if (!receipt.Active && receipt.Expires <= _floor)
            {
                return new LatticeOperationStatus(LatticeOperationStateEnum.Expired);
            }

            answer = receipt.Answer(id);
        }

        return answer.Status();
    }

    // Whether Admit answers a write of the id at once from its receipt, with its outcome or as expired, so that it
    // neither executes nor joins an attempt.
    public bool HoldsAnswer(LatticeOperationId id)
    {
        lock (_writes)
        {
            if (_lifecycle.Read().HasEnded || id.History != _history)
            {
                return false;
            }

            var slot = Find(id);
            if (slot == 0)
            {
                return !Accepts(id.Generation);
            }

            ref var receipt = ref Receipt(slot);
            return !receipt.Active && (_floor >= receipt.Expires || receipt.Sequence != 0 || receipt.Error != default);
        }
    }

    // Before capturing a fresh delete, or attempting a delete with an existing
    // ID. A repeat with a receipt never needs another slot. A forwarded delete
    // waits until its deadline at most (ForwardedDeadline).
    public ValueTask<bool> ReserveDeleteAsync(LatticeOperationId id, long started, ForwardedDeadline? deadline, CancellationToken token)
    {
        LinkedListNode<TaskCompletionSource> waiting;
        lock (_writes)
        {
            AdvanceTime();
            if (id.IsValid && (Find(id) != 0 || !Accepts(id.Generation)))
            {
                return new ValueTask<bool>(false);
            }

            if (_waiting.Count == 0 && HasDeleteRoom())
            {
                _reserved++;
                return new ValueTask<bool>(true);
            }

            waiting = _waiting.AddLast(NewSignal());
        }

        return WaitForRoomAsync(waiting, id, started, deadline, token);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // For a delete that waits for its room.
    private void ThrowIfEnded()
    {
        var state = _lifecycle.Read();
        if (state.HasEnded)
        {
            throw NotExecutedFailure.OfEnd(state);
        }
    }

    private async ValueTask<bool> WaitForRoomAsync(LinkedListNode<TaskCompletionSource> waiting,
        LatticeOperationId id, long started, ForwardedDeadline? deadline, CancellationToken token)
    {
        var acquired = false;
        try
        {
            while (true)
            {
                Task signal;
                TimeSpan remaining;
                using (_writes.EnterScope())
                {
                    ThrowIfEnded();
                    token.ThrowIfCancellationRequested();
                    remaining = _timeout - _time.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero)
                    {
                        throw new LatticeException(LatticeErrorEnum.Unavailable,
                            "The admission deadline elapsed before this delete could start.");
                    }

                    if (deadline is { } forwarded)
                    {
                        var left = forwarded.Left(_time);
                        remaining = left > TimeSpan.Zero ? TimeSpan.FromTicks(Math.Min(remaining.Ticks, left.Ticks)) : throw ForwardedOrigin.DeadlinePassed();
                    }

                    AdvanceTime();
                    if (id.IsValid && (Find(id) != 0 || !Accepts(id.Generation)))
                    {
                        return false;
                    }

                    if (_waiting.First == waiting)
                    {
                        if (HasDeleteRoom())
                        {
                            _reserved++;
                            acquired = true;
                            return true;
                        }

                        if (_oldest != 0)
                        {
                            ref var first = ref Entry(_oldest);
                            var possible = first.Expires;
                            if (Open(first.Generation))
                            {
                                possible = Math.Max(possible, _generationStart +
                                    (first.Generation - _generation + 2) * WriteCoordinator.GenerationDuration.Ticks);
                            }

                            if (possible > _floor)
                            {
                                remaining = TimeSpan.FromTicks(Math.Min(remaining.Ticks, possible - _floor));
                            }
                        }
                    }

                    if (waiting.Value.Task.IsCompleted)
                    {
                        waiting.Value = NewSignal();
                    }

                    signal = waiting.Value.Task;
                    if (_waiting.First == waiting)
                    {
                        _wake = waiting.Value;
                        ThrowIfEnded();
                    }
                }

                try
                {
                    await signal.WaitAsync(PeerDeadline.TimerDelay(remaining), _time, token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // A promised expiry or the admission deadline. Decide under Writes.
                }
            }
        }
        finally
        {
            using (_writes.EnterScope())
            {
                var first = _waiting.First == waiting;
                _waiting.Remove(waiting);
                if (first)
                {
                    _wake = _waiting.First?.Value;
                    if (!acquired)
                    {
                        Wake();
                    }
                }
            }
        }
    }

    public void ReleaseReservation()
    {
        _reserved--;
        Wake();
    }

    // Close can notify without taking Writes. All continuations are asynchronous.
    public void Wake() => _wake?.TrySetResult();

    // Under Writes. A duplicate joins the active execution or takes its recorded answer.
    // A new or resumed execution gets the receipt's bitmap. Its slot stays private.
    // A fresh receipt whose page the budget refuses waits for its place (TryPlace).
    public ValueTask<OperationAnswer>? Admit(in OperationIdentity operation, in WriteSubmission submission,
        out UpdateBitmap updates)
    {
        updates = default;
        AdvanceTime();
        var id = operation.Id;
        var slot = Find(id);
        var fingerprint = new LatticeFingerprint(operation.Fingerprint);
        if (slot != 0)
        {
            // An active attempt never expires before its outcome: a matching repeat joins it.
            ref var existing = ref Receipt(slot);
            if (_floor >= existing.Expires && (!existing.Active || existing.Fingerprint != fingerprint))
            {
                throw Expired(id);
            }

            if (existing.Fingerprint != fingerprint)
            {
                throw new LatticeException(LatticeErrorEnum.OperationConflict,
                    "The operation ID was already used for a different request.")
                { OperationId = id };
            }

            if (existing.Active)
            {
                existing.Joined ??= new TaskCompletionSource<OperationAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
                return new ValueTask<OperationAnswer>(existing.Joined.Task);
            }

            if (existing.Sequence != 0 || existing.Error != default)
            {
                return new ValueTask<OperationAnswer>(existing.Answer(id));
            }

            existing.Active = true;
            updates = existing.Updates;
            return null;
        }

        var range = RangeOf(id.Generation);
        if (!Accepts(id.Generation, range))
        {
            throw Expired(id);
        }

        // The receipt expires the window of its generation after its admission.
        updates = new UpdateBitmap(submission.CommandCount(), null);
        var receipt = new OperationReceipt
        {
            Value = id.Value,
            Generation = id.Generation,
            Expires = _floor + _ranges[range].Retention,
            Fingerprint = fingerprint,
            Active = true,
            Updates = updates,
        };

        try
        {
            EnsureRoom(submission.IsDelete);
        }
        catch (BudgetRefusedException)
        {
            _unplaced.Add(receipt);
            return null;
        }

        Place(receipt);
        return null;
    }

    // Under Writes, at each try of a write until its receipt has its place: false while the budget still refuses
    // the page, which the write's resolution then tries again.
    public bool TryPlace(PendingWrite write)
    {
        var slot = Find(write.OperationId);
        if (slot > 0)
        {
            return true;
        }

        try
        {
            EnsureRoom(write.IsDelete);
        }
        catch (BudgetRefusedException)
        {
            return false;
        }

        var index = -slot - 1;
        var receipt = _unplaced[index];
        _unplaced.RemoveAt(index);
        Place(receipt);
        return true;
    }

    public bool HasUnplaced => _unplaced.Count != 0;

    // The refusal of a write whose page the budget still refuses after its resolution. Never inlined: it is cold,
    // and TryPrepare, which calls it, is inlined into the path every write runs (TryPrepareTwice).
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static LatticeException RefusalForMemory() => new(LatticeErrorEnum.WriteRejected,
        "The memory budget cannot hold the results of operations.")
    {
        Limit = LatticeLimitEnum.Memory,
    };

    // Under Writes, with room for one more receipt: links it newest in order of placement.
    private void Place(in OperationReceipt receipt)
    {
        var slot = ++_count;
        ref var entry = ref Entry(slot);
        entry = receipt;
        entry.Earlier = _newest;
        Link(slot);
        if (_oldest == 0)
        {
            _oldest = slot;
        }
        else
        {
            Entry(_newest).Later = slot;
        }

        _newest = slot;
    }

    public static async ValueTask<OperationAnswer> JoinAsync(ValueTask<OperationAnswer> duplicate,
        LatticeOperationId id, long started, TimeProvider time, TimeSpan timeout, CancellationToken token,
        Action<Task>? uncertainJoin)
    {
        if (!duplicate.IsCompletedSuccessfully)
        {
            var joined = duplicate.AsTask();
            try
            {
                while (!joined.IsCompleted)
                {
                    token.ThrowIfCancellationRequested();
                    var remaining = timeout - time.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    try
                    {
                        await joined.WaitAsync(PeerDeadline.TimerDelay(remaining), time, token).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // A notification can arrive before the deadline or after publication.
                    }
                }
            }
            finally
            {
                // Hand off responsibility before the duplicate's caller can release a lock.
                if (!joined.IsCompleted)
                {
                    uncertainJoin?.Invoke(joined);
                }
            }

            duplicate = new ValueTask<OperationAnswer>(joined);
        }

        // A cancellation callback may still be queued when the result arrives.
        token.ThrowIfCancellationRequested();
        if (duplicate.IsCompletedSuccessfully)
        {
            var completed = duplicate.Result;
            if (completed.CompletedAt == 0 || time.GetElapsedTime(started, completed.CompletedAt) < timeout)
            {
                return completed;
            }
        }

        throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome,
            "The original request did not have a known result before the deadline.")
        { OperationId = id };
    }

    // A forwarded write does not say whether it repeats an ID, so the text serves a new write and a repeat.
    public static LatticeException Expired(LatticeOperationId id) => new(LatticeErrorEnum.OperationExpired,
        "The ID of this call is too old to be accepted, so the call never executed. If it was a new write, send it again as a new write. " +
        "If it repeated an ID, an earlier call may have run: read the data before you decide on a new write.")
    { OperationId = id };

    // A write that ends without its place leaves no receipt, as a write refused before admission.
    public void Complete(PendingWrite write)
    {
        var slot = Find(write.OperationId);
        if (slot < 0)
        {
            var unplaced = _unplaced[-slot - 1];
            _unplaced.RemoveAt(-slot - 1);
            if (write.Failure is LatticeException failure)
            {
                failure.OperationId = write.OperationId;
            }

            unplaced.Joined?.SetResult(unplaced.Answer(write.OperationId) with
            {
                CompletedAt = _time.GetTimestamp(),
                Transient = write.Failure,
            });
            return;
        }

        ref var entry = ref Entry(slot);
        entry.Active = false;
        Exception? transient = write.Failure;
        if (write.Failure is null)
        {
            entry.Sequence = write.Outcome.Position.Sequence;
            entry.Changed = write.Outcome.Changed;
        }
        else if (write.Failure is LatticeException refusal)
        {
            refusal.OperationId = write.OperationId;
            if (LatticeOperationStatus.IsTerminalRejection(refusal.Error))
            {
                entry.Error = refusal.Error;
                entry.Member = refusal.OperationIndex;
                entry.IndexName = refusal.IndexName;
                transient = null;
                if (entry.Updates.Bits is { } bits)
                {
                    _budget.Release(bits);
                    entry.Updates = default;
                }
            }
        }

        if (entry.Joined is { } joined)
        {
            entry.Joined = null;
            // A direct single join dropped even its key. Supply the original
            // attempted key only to these callers, never to the receipt.
            joined.SetResult(entry.Answer(write.OperationId) with
            {
                CompletedAt = _time.GetTimestamp(),
                Transient = transient,
                JoinedKey = entry.IndexName is not null && entry.Member is null ? write.Key.AttemptedKey() : null,
            });
        }

        if (_oldest == slot && entry.Expires <= _floor)
        {
            Wake();
        }
    }

    public void Maintain()
    {
        AdvanceTime();
        DropEndedRanges();
        Retire();
        Wake();
    }

    // A caller can keep a set after close. Drop the table here as the
    // instance clears its full charge, including outstanding bitmaps.
    public void Clear()
    {
        _pages = [];
        _buckets = [];
        _unplaced.Clear();
    }

    private bool HasDeleteRoom()
    {
        try
        {
            EnsureRoom(delete: true);
            return true;
        }
        catch (BudgetRefusedException)
        {
            return false;
        }
    }

    // The record of the outcomes of the commands of an update comes later, at its first try
    // (WriteCoordinator.TryMakeUpdates).
    private void EnsureRoom(bool delete)
    {
        Retire();
        if (_pageCount * PageSize - _count <= _reserved + (delete ? 0 : 1))
        {
            AddPage();
        }
    }

    // Under Writes, once the write has made the record of the outcomes of its commands: its receipt shares it.
    public void ShareUpdates(PendingWrite write) => Receipt(Find(write.OperationId)).Updates = write.Updates;

    private void Retire()
    {
        // Bound each turn, including work on the submitting thread.
        for (var left = PageSize; _oldest != 0 && left > 0; left--)
        {
            ref var entry = ref Entry(_oldest);
            if (entry.Active || entry.Expires > _floor || Open(entry.Generation))
            {
                break;
            }

            var slot = _oldest;
            Unlink(slot);
            if (entry.Updates.Bits is { } bits)
            {
                _budget.Release(bits);
            }

            _oldest = entry.Later;
            if (_oldest == 0)
            {
                _newest = 0;
            }
            else
            {
                Entry(_oldest).Earlier = 0;
            }

            if (slot != _count)
            {
                MoveLastTo(slot);
            }

            Entry(_count--) = default;
        }

        // Keep reserved places and one slot for a delete. The last page
        // can go even if the table has never been completely idle.
        while (_pageCount > 1 && (_pageCount - 1) * PageSize > _count + _reserved)
        {
            _budget.Release(_pages[--_pageCount]);
            _pages[_pageCount] = null!;
        }

        if (_pages.Length > 1 && (_pageCount == 1 || _pageCount <= _pages.Length / 4))
        {
            try
            {
                Resize(_pageCount == 1 ? 1 : _pages.Length / 2);
            }
            catch (BudgetRefusedException)
            {
                // Retry on a later turn when both arrays can coexist.
            }
        }
    }

    // Close a gap without disturbing admission order. Only the two
    // neighbours and one bucket can still refer to the former last slot.
    private void MoveLastTo(int slot)
    {
        Unlink(_count);
        ref var entry = ref Entry(slot);
        entry = Entry(_count);
        Link(slot);
        if (entry.Earlier == 0)
        {
            _oldest = slot;
        }
        else
        {
            Entry(entry.Earlier).Later = slot;
        }

        if (entry.Later == 0)
        {
            _newest = slot;
        }
        else
        {
            Entry(entry.Later).Earlier = slot;
        }
    }

    private int Find(LatticeOperationId id)
    {
        if (id.History != _history)
        {
            throw PositionClock.OtherHistory();
        }

        for (var slot = Bucket(id.Value); slot != 0; slot = Entry(slot).Next)
        {
            ref var entry = ref Entry(slot);
            if (entry.Value == id.Value && entry.Generation == id.Generation)
            {
                return slot;
            }
        }

        return _unplaced.Count == 0 ? 0 : FindUnplaced(id);
    }

    // -(index + 1) of a receipt still waiting for its place; 0 when there is none. A linear scan, made only while
    // writes wait without a place.
    private int FindUnplaced(LatticeOperationId id)
    {
        for (var index = 0; index < _unplaced.Count; index++)
        {
            if (_unplaced[index].Value == id.Value && _unplaced[index].Generation == id.Generation)
            {
                return -index - 1;
            }
        }

        return 0;
    }

    // The receipt Find gave: in the table, or one still waiting for its place.
    private ref OperationReceipt Receipt(int slot) =>
        ref slot > 0 ? ref Entry(slot) : ref CollectionsMarshal.AsSpan(_unplaced)[-slot - 1];

    private ref int Bucket(Guid value) => ref _buckets[HashCode.Combine(value) & (_buckets.Length - 1)];

    private ref OperationReceipt Entry(int slot) => ref _pages[(slot - 1) / PageSize][(slot - 1) % PageSize];

    private void Link(int slot)
    {
        ref var entry = ref Entry(slot);
        ref var head = ref Bucket(entry.Value);
        entry.Next = head;
        head = slot;
    }

    private void Unlink(int slot)
    {
        ref var entry = ref Entry(slot);
        ref var link = ref Bucket(entry.Value);
        while (link != slot)
        {
            link = ref Entry(link).Next;
        }

        link = entry.Next;
    }

    private void AddPage()
    {
        if (_pageCount == int.MaxValue / PageSize)
        {
            throw new BudgetRefusedException(LatticeLimitEnum.Memory);
        }

        var page = _budget.Allocate<OperationReceipt>(PageSize);
        try
        {
            if (_pageCount == _pages.Length)
            {
                Resize(_pages.Length * 2);
            }
        }
        catch
        {
            _budget.Release(page);
            throw;
        }

        _pages[_pageCount++] = page;
    }

    // Publish the replacement directory and buckets together. A failed
    // reservation leaves both the layout and its charge unchanged.
    private void Resize(int length)
    {
        var buckets = _budget.Allocate<int>((int)Math.Min((long)length * PageSize, 1L << 30));
        try
        {
            _budget.Grow(ref _pages, length);
        }
        catch
        {
            _budget.Release(buckets);
            throw;
        }

        _budget.Release(_buckets);
        _buckets = buckets;
        for (var slot = 1; slot <= _count; slot++)
        {
            Link(slot);
        }
    }

    public void ReportHeld(List<HeldArray> held)
    {
        const string owner = nameof(OperationReceipts);
        held.Add(new HeldArray(owner, typeof(OperationReceipt[]), _pages.Length));
        held.Add(new HeldArray(owner, typeof(int), _buckets.Length));
        for (var page = 0; page < _pageCount; page++)
        {
            held.Add(new HeldArray(owner, typeof(OperationReceipt), PageSize));
        }

        for (var slot = _oldest; slot != 0; slot = Entry(slot).Later)
        {
            if (Entry(slot).Updates.Bits is { } bits)
            {
                held.Add(new HeldArray(owner, typeof(byte), bits.Length));
            }
        }
    }
}
