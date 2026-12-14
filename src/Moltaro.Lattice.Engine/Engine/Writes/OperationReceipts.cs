using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// The MemoryOnly master's admission and result table (docs/design/operation-retry-protocol.md).
// Writes protects every transition, including retirement. A page keeps slots stable
// while another page is added. Bucket links find an ID directly. Admission links
// order reclamation. Retiring a settled entry requires both expiry and closure
// of its generation, so even a short promise never permits re-execution.
//
// Only a single delete may take the last place. A fresh delete reserves a
// place before capturing its operation ID outside Writes. At saturation the
// oldest caller tries again after reclamation, the expected expiry, or a
// release. Waiting and application callbacks always run outside Writes.
internal sealed class OperationReceipts
{
    private const int PageSize = 128;
    private readonly Lock _writes;
    private readonly InstanceLifecycle _lifecycle;
    private readonly MemoryBudget _budget;
    private readonly ulong _history;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private readonly LinkedList<TaskCompletionSource> _waiting = [];
    private volatile TaskCompletionSource? _wake;
    private OperationReceipt[][] _pages;
    private int[] _buckets;
    private int _pageCount;
    private int _free;
    private int _available;
    private int _reserved;
    private int _oldest;
    private int _newest;
    private long _floor;
    private long _generation = 1;
    private long _firstGeneration = 1;
    private long _generationStart;
    private TimeSpan _retention;

    public OperationReceipts(Lock writes, InstanceLifecycle lifecycle, MemoryBudget budget, ulong history,
        TimeProvider time, LatticeDatabaseOptions options)
    {
        _writes = writes;
        _lifecycle = lifecycle;
        _budget = budget;
        _history = history;
        _time = time;
        _timeout = options.OperationAdmissionTimeout;
        _retention = options.OperationRetention;
        _generationStart = _floor = time.GetUtcNow().UtcTicks;
        _pages = budget.Allocate<OperationReceipt[]>(1);
        _buckets = budget.Allocate<int>(PageSize);
        AddPage();
    }

    public long Generation
    {
        get
        {
            // A sender checks before each transaction. It need not compete
            // with publishers while the advertised interval is still current.
            if (_time.GetUtcNow().UtcTicks - Volatile.Read(ref _generationStart) < WriteCoordinator.GenerationDuration.Ticks)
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

    public void ChangeRetention(TimeSpan retention)
    {
        AdvanceTime();
        Volatile.Write(ref _generation, _generation + 1);
        _firstGeneration = _generation;
        Volatile.Write(ref _generationStart, _floor);
        _retention = retention;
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
                return new LatticeOperationStatus(Open(id.Generation) ? LatticeOperationStateEnum.Unknown : LatticeOperationStateEnum.Expired);
            }

            ref var receipt = ref Entry(slot);
            if (receipt.Expires <= _floor)
            {
                return new LatticeOperationStatus(LatticeOperationStateEnum.Expired);
            }

            answer = receipt.Answer(id);
        }

        return answer.Status();
    }

    // Before capturing a fresh delete, or attempting a delete with an existing
    // ID. A repeat with a receipt never needs another slot.
    public ValueTask<bool> ReserveDeleteAsync(LatticeOperationId id, long started, CancellationToken token)
    {
        LinkedListNode<TaskCompletionSource> waiting;
        lock (_writes)
        {
            AdvanceTime();
            if (id.IsValid && (Find(id) != 0 || !Open(id.Generation)))
            {
                return new ValueTask<bool>(false);
            }

            if (_waiting.Count == 0 && HasRoom(delete: true))
            {
                _reserved++;
                return new ValueTask<bool>(true);
            }

            waiting = _waiting.AddLast(NewSignal());
        }

        return WaitForRoomAsync(waiting, id, started, token);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async ValueTask<bool> WaitForRoomAsync(LinkedListNode<TaskCompletionSource> waiting,
        LatticeOperationId id, long started, CancellationToken token)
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
                    _lifecycle.Read().ThrowForRead();
                    token.ThrowIfCancellationRequested();
                    remaining = _timeout - _time.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero)
                    {
                        throw new LatticeException(LatticeErrorEnum.Unavailable,
                            "The admission deadline elapsed before this delete could start.");
                    }

                    AdvanceTime();
                    if (id.IsValid && (Find(id) != 0 || !Open(id.Generation)))
                    {
                        return false;
                    }

                    if (_waiting.First == waiting)
                    {
                        if (HasRoom(delete: true))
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
                        _lifecycle.Read().ThrowForRead();
                    }
                }

                try
                {
                    await signal.WaitAsync(remaining, _time, token).ConfigureAwait(false);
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

    // Under Writes. A returned slot belongs to exactly one execution. A
    // terminal or active duplicate instead takes its immutable outcome.
    public int Admit(in OperationIdentity operation, in WriteSubmission submission,
        out ValueTask<OperationAnswer> duplicate)
    {
        duplicate = default;
        AdvanceTime();
        var id = operation.Id;
        var slot = Find(id);
        var fingerprint = new LatticeFingerprint(operation.Fingerprint);
        if (slot != 0)
        {
            ref var existing = ref Entry(slot);
            if (_floor >= existing.Expires)
            {
                throw Expired(id);
            }

            if (existing.Fingerprint != fingerprint)
            {
                throw new LatticeException(LatticeErrorEnum.OperationConflict,
                    "The operation ID was already used for a different request.") { OperationId = id };
            }

            if (existing.Active)
            {
                existing.Joined ??= new TaskCompletionSource<OperationAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
                duplicate = new ValueTask<OperationAnswer>(existing.Joined.Task);
                return 0;
            }

            if (existing.Sequence != 0 || existing.Error != default)
            {
                duplicate = new ValueTask<OperationAnswer>(existing.Answer(id));
                return 0;
            }

            existing.Active = true;
            return slot;
        }

        if (!Open(id.Generation))
        {
            throw Expired(id);
        }

        if (!HasRoom(submission.IsDelete))
        {
            throw WriteRejection.Of(LatticeLimitEnum.Memory);
        }

        var count = submission.CommandCount();
        var bits = count == 0 ? null : _budget.Allocate<byte>(UpdateOutcome.BitmapLength(count));
        slot = _free;
        ref var entry = ref Entry(slot);
        _free = entry.Next;
        _available--;
        entry = new OperationReceipt
        {
            Value = id.Value,
            Generation = id.Generation,
            Expires = _floor + _retention.Ticks,
            Fingerprint = fingerprint,
            Active = true,
            Updates = new UpdateBitmap(count, bits),
        };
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
        return slot;
    }

    public async ValueTask<OperationAnswer> JoinAsync(ValueTask<OperationAnswer> duplicate,
        LatticeOperationId id, long started, CancellationToken token)
    {
        if (duplicate.IsCompletedSuccessfully)
        {
            var completed = duplicate.Result;
            if (completed.CompletedAt == 0 || _time.GetElapsedTime(started, completed.CompletedAt) < _timeout)
            {
                return completed;
            }
        }
        else
        {
            var remaining = _timeout - _time.GetElapsedTime(started);
            if (remaining > TimeSpan.Zero)
            {
                var joined = duplicate.AsTask();
                try
                {
                    var answer = await joined.WaitAsync(remaining, _time, token).ConfigureAwait(false);
                    if (_time.GetElapsedTime(started, answer.CompletedAt) < _timeout)
                    {
                        return answer;
                    }
                }
                catch (TimeoutException)
                {
                    if (joined.IsCompletedSuccessfully && _time.GetElapsedTime(started, joined.Result.CompletedAt) < _timeout)
                    {
                        return joined.Result;
                    }
                }
            }
        }

        throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome,
            "The original request did not have a known result before the deadline.") { OperationId = id };
    }

    public static LatticeException Expired(LatticeOperationId id) => new(LatticeErrorEnum.OperationExpired,
        "This operation ID is no longer valid for execution. Reconcile the original outcome.") { OperationId = id };

    public bool Expired(int slot)
    {
        AdvanceTime();
        return Entry(slot).Expires <= _floor;
    }

    public void Complete(PendingWrite write)
    {
        ref var entry = ref Entry(write.Receipt);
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
            if (refusal.Error is LatticeErrorEnum.ValidationFailed or LatticeErrorEnum.NotFound or
                LatticeErrorEnum.DuplicateKey or LatticeErrorEnum.RevisionConflict or
                LatticeErrorEnum.UniqueConstraintViolation or LatticeErrorEnum.UpdateTargetMissing)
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
            joined.SetResult(entry.Answer(write.OperationId) with { CompletedAt = _time.GetTimestamp(), Transient = transient });
        }

        if (_oldest == write.Receipt && entry.Expires <= _floor)
        {
            Wake();
        }
    }

    public UpdateBitmap Updates(int slot) => Entry(slot).Updates;

    public void Maintain()
    {
        AdvanceTime();
        Retire();
        Wake();
    }

    // A caller can keep a set after close. Drop the table here as the
    // instance clears its full charge, including outstanding bitmaps.
    public void Clear()
    {
        _pages = [];
        _buckets = [];
    }

    private bool HasRoom(bool delete)
    {
        Retire();
        if (_available > _reserved + (delete ? 0 : 1))
        {
            return true;
        }

        try
        {
            AddPage();
            return true;
        }
        catch (BudgetRefusedException)
        {
            return false;
        }
    }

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

            ref var link = ref Bucket(entry.Value);
            while (link != _oldest)
            {
                link = ref Entry(link).Next;
            }

            link = entry.Next;
            if (entry.Updates.Bits is { } bits)
            {
                _budget.Release(bits);
            }

            var later = entry.Later;
            entry = default;
            entry.Next = _free;
            _free = _oldest;
            _oldest = later;
            _available++;
        }

        if (_oldest == 0 && _pageCount > 1 && _reserved <= PageSize)
        {
            for (var page = 1; page < _pageCount; page++)
            {
                _budget.Release(_pages[page]);
                _pages[page] = null!;
            }

            _pageCount = 1;
            _budget.Grow(ref _pages, 1);
            _budget.Grow(ref _buckets, PageSize);
            _free = _available = 0;
            LinkPage(0);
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

        return 0;
    }

    private ref int Bucket(Guid value) => ref _buckets[HashCode.Combine(value) & (_buckets.Length - 1)];

    private ref OperationReceipt Entry(int slot) => ref _pages[(slot - 1) / PageSize][(slot - 1) % PageSize];

    private void Link(int slot)
    {
        ref var entry = ref Entry(slot);
        ref var head = ref Bucket(entry.Value);
        entry.Next = head;
        head = slot;
    }

    private void LinkPage(int page)
    {
        for (var slot = page * PageSize + 1; slot <= (page + 1) * PageSize; slot++)
        {
            Entry(slot).Next = _free;
            _free = slot;
        }

        _available += PageSize;
    }

    private void AddPage()
    {
        if (_pageCount == int.MaxValue / PageSize)
        {
            throw new BudgetRefusedException(LatticeLimitEnum.Memory);
        }

        if (_pageCount == _pages.Length)
        {
            _budget.Grow(ref _pages, _pages.Length * 2);
        }

        if (_pageCount * PageSize == _buckets.Length && _buckets.Length <= Array.MaxLength / 2)
        {
            var buckets = _budget.Allocate<int>(_buckets.Length * 2);
            _budget.Release(_buckets);
            _buckets = buckets;
            for (var slot = _oldest; slot != 0; slot = Entry(slot).Later)
            {
                Link(slot);
            }
        }

        _pages[_pageCount] = _budget.Allocate<OperationReceipt>(PageSize);
        LinkPage(_pageCount++);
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
