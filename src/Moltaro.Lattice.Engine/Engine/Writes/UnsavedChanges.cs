using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// What the saved base of a Durable master is missing: the stored root IDs of the roots deleted since it was
// saved, or the position from which the journal holds those the list could not take, and the journal bytes and
// the time of the oldest change since then, which start a checkpoint (docs/design/checkpoint-and-load.md,
// "Checkpoint", steps 1 to 3 and 5). Under the lock of the writes, but Wake, which runs after it, the IDs a
// checkpoint reads, which no write changes once recorded, and the bytes its schedule reads (BytesSinceTake).
internal sealed class UnsavedChanges
{
    public const int PageIds = 1024;

    private static readonly long PageBytes = MemoryBudget.ArrayBytes<long>(PageIds);

    private readonly MemoryBudget _budget;

    private readonly TimeProvider _time;

    private readonly long _journalBytes;

    // Pages of PageIds IDs, charged to the budget, the oldest ID at the head of the first page.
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

    private ulong? _unlistedSince;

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

    // Under the lock: the position of the oldest delete whose stored root ID the list does not hold and that no
    // checkpoint has taken; null when there is none.
    public ulong? UnlistedSince => _unlistedSince;

    // Released after the lock when a change made a checkpoint due or gave a waiting one its first deadline.
    public SemaphoreSlim Signal => _wake;

    // Under the lock, for a delete committed at the position, after its group committed or as the open replays
    // it: lists its stored root ID while the pages have room or the budget gives a page within its limit;
    // otherwise sets UnlistedSince to the position when it is null. Nothing is refused and nothing waits: the
    // journal holds the ID, and the next checkpoint reads it back from there.
    public void Record(long storedRootId, ulong position)
    {
        var place = _head + _count;
        if (place == _pages.Count * PageIds && !TryAddPage())
        {
            _unlistedSince ??= position;
            return;
        }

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

    // Under the lock, at the second take of a checkpoint: UnlistedSince, cleared, so that a delete unlisted
    // after the take sets it afresh.
    public ulong? TakeUnlisted()
    {
        var taken = _unlistedSince;
        _unlistedSince = null;
        return taken;
    }

    // Under the lock, when a checkpoint failed before its last save committed: the deletes from the taken
    // position on are still to be read, so UnlistedSince is the older of the two.
    public void GiveBackUnlisted(ulong? taken)
    {
        if (taken is { } since)
        {
            _unlistedSince = _unlistedSince is { } later ? Math.Min(later, since) : since;
        }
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
    // pages they emptied, but the last, so that one page is always held.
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

    // Under the lock: the list of the pages and each page, the first held from open.
    public void ReportHeld(List<HeldArray> held)
    {
        held.Add(new HeldArray(nameof(UnsavedChanges), typeof(long[]), _pages.Capacity));
        foreach (var page in _pages)
        {
            held.Add(new HeldArray(nameof(UnsavedChanges), typeof(long), page.Length));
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
