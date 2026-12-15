using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// What the saved base of a Durable master is missing (docs/design/checkpoint-and-load.md, "Checkpoint"):
// the stored root IDs of the roots deleted since the base was saved, whose rows the next checkpoint
// removes, and the journal bytes and the time of the oldest change since then, which start it. A write
// that deletes, and a journal replayed at open, record here; the checkpoint (Engine.Persistence.Checkpoint)
// takes the bytes and the time when it begins, gives them back when it fails, and forgets the IDs it removed
// once its position moved, so a failed checkpoint loses none.
//
// The IDs lie in pages of PageIds, charged to the budget, from the oldest at the head of the first page. A
// group reserves room for its deletes when it is encoded (Reserve), so that recording a published delete
// never allocates and never fails. Reserve also keeps a free page ahead when the budget allows it: a write
// is refused for this room only when the pages hold no room for it and the budget none for another page,
// which takes PageIds deletes in a row with the budget full. Everything is under the lock of the writes,
// but Wake, which runs after it, the IDs a checkpoint reads, which no write changes once recorded, and
// the bytes the schedule of a checkpoint reads (BytesSinceTake).
internal sealed class UnsavedChanges
{
    public const int PageIds = 1024;

    private static readonly long PageBytes = MemoryBudget.ArrayBytes<long>(PageIds);

    private readonly MemoryBudget _budget;

    private readonly TimeProvider _time;

    private readonly long _journalBytes;

    private readonly List<long[]> _pages = [];

    private readonly SemaphoreSlim _wake = new(0, 1);

    // The first ID in the first page, and how many follow it.
    private int _head;

    private int _count;

    // The journal bytes published since the base was saved, and when the first of them was; null while
    // none was. A journal replayed at open is due at once.
    private long _bytes;

    private long? _since;

    private bool _dueAtOnce;

    // At open, with the first page and the room for the first pages in the list; BudgetRefusedException when
    // the budget has no room for them.
    public UnsavedChanges(MemoryBudget budget, TimeProvider time, long journalBytes)
    {
        _budget = budget;
        _time = time;
        _journalBytes = journalBytes;
        if (!TryAddPage())
        {
            throw new BudgetRefusedException(LatticeLimitEnum.Memory);
        }
    }

    public TimeProvider Time => _time;

    // The journal bytes that start a checkpoint (LatticeDatabaseOptions.CheckpointJournalBytes).
    public long JournalBytes => _journalBytes;

    // The journal bytes published since the checkpoint running took what the base was missing (Take). Read
    // without the lock by the schedule of that checkpoint (Persistence.CheckpointSchedule): a long is read
    // whole, and a value a moment old only moves a pause by one nap.
    public long BytesSinceTake => Volatile.Read(ref _bytes);

    public int Count => _count;

    // Released after the lock when a change made a checkpoint due or gave a waiting one its first deadline.
    public SemaphoreSlim Signal => _wake;

    // Under the lock: room for the deletes of the group encoded so far, this write's included.
    // BudgetRefusedException, Memory, when there is none.
    public void Reserve(int deletes)
    {
        var room = (long)_pages.Count * PageIds - _head - _count;
        if (deletes == 0 || room >= deletes + PageIds)
        {
            return;
        }

        while (room < deletes + PageIds)
        {
            if (!TryAddPage())
            {
                if (room < deletes)
                {
                    throw new BudgetRefusedException(LatticeLimitEnum.Memory);
                }

                return;
            }

            room += PageIds;
        }
    }

    // At open, for a delete the journal replays: room and the ID at once.
    public void Add(long storedRootId)
    {
        Reserve(1);
        Record(storedRootId);
    }

    // Under the lock, after a group committed, within the room it reserved.
    public void Record(long storedRootId)
    {
        var place = _head + _count;
        _pages[place / PageIds][place % PageIds] = storedRootId;
        _count = checked(_count + 1);
    }

    // Under the lock, once a group published the journal bytes given. True when Wake should run after it:
    // the first change since the base, which gives the waiting checkpoint a deadline, or the change that
    // reached the size that starts one.
    public bool Published(long bytes)
    {
        if (bytes == 0)
        {
            return false;
        }

        var first = _since is null;
        _since ??= _time.GetTimestamp();

        var reached = _bytes < _journalBytes && _bytes + bytes >= _journalBytes;
        _bytes += bytes;

        return first || reached;
    }

    // At open, after replaying the journal after the base: the bytes replayed, due at once.
    public void Replayed(long bytes)
    {
        _bytes += bytes;
        _since = _time.GetTimestamp();
        _dueAtOnce = true;
    }

    // After the lock.
    public void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Another publication woke the checkpoint first.
            }
        }
    }

    // Under the lock: how long until a checkpoint is due, zero when it is, null while nothing is missing.
    public TimeSpan? Due(TimeSpan age)
    {
        if (_dueAtOnce || _bytes >= _journalBytes)
        {
            return TimeSpan.Zero;
        }

        if (_since is not { } since)
        {
            return null;
        }

        var left = age - _time.GetElapsedTime(since);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    // Under the lock, when a checkpoint begins: what it will save.
    public (long Bytes, long? Since, bool DueAtOnce) Take()
    {
        var taken = (_bytes, _since, _dueAtOnce);
        _bytes = 0;
        _since = null;
        _dueAtOnce = false;
        return taken;
    }

    // Under the lock, when a checkpoint failed: what it took is still missing.
    public void GiveBack((long Bytes, long? Since, bool DueAtOnce) taken)
    {
        if (taken.Since is not { } since)
        {
            return;
        }

        _dueAtOnce |= taken.DueAtOnce;
        _bytes += taken.Bytes;
        _since = _since is { } later ? Math.Min(later, since) : since;
    }

    // Under the lock: the first count IDs, oldest first, in the pieces of the pages that hold them. They do
    // not change until Forget.
    public List<ReadOnlyMemory<long>> Oldest(int count)
    {
        var pieces = new List<ReadOnlyMemory<long>>();
        var place = _head;
        while (count > 0)
        {
            var offset = place % PageIds;
            var length = Math.Min(count, PageIds - offset);
            pieces.Add(_pages[place / PageIds].AsMemory(offset, length));
            place += length;
            count -= length;
        }

        return pieces;
    }

    // Under the lock, once the rows of the oldest count IDs are removed for good: lets them go, and the
    // pages they emptied, but one that stays ahead.
    public void Forget(int count)
    {
        _head += count;
        _count -= count;
        while (_head >= PageIds && _pages.Count > 1)
        {
            _budget.Release(_pages[0]);
            _pages.RemoveAt(0);
            _head -= PageIds;
        }

        if (_count == 0)
        {
            _head = 0;
        }
    }

    private bool TryAddPage()
    {
        if (_pages.Count == _pages.Capacity)
        {
            var capacity = Math.Max(4, _pages.Capacity * 2);
            if (!_budget.TryReserve(MemoryBudget.ArrayBytes<long[]>(capacity), lendsReserve: false))
            {
                return false;
            }

            if (_pages.Capacity != 0)
            {
                _budget.Release(MemoryBudget.ArrayBytes<long[]>(_pages.Capacity));
            }

            _pages.Capacity = capacity;
        }

        if (!_budget.TryReserve(PageBytes, lendsReserve: false))
        {
            return false;
        }

        _pages.Add(new long[PageIds]);
        return true;
    }
}
