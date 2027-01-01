using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.Storage.Budgeting;

// The memory budget of one instance, charged by structure: what it charges and when, the arrays released
// after the reads, the reserve for one delete and the wait are docs/design/storage-and-maintenance.md, "The
// memory budget". The charge is one counter changed by compare-and-swap, which close replaces by a closed
// mark; the lock is taken only by the waiter and by a release that finds its flag set (_waiting). No lock is
// held across an allocation, I/O or a wait. A structure made alone in a test takes an unlimited budget.
//
// Each load of a child has a budget of its own (ForLoad), whose every charge is one of the instance too, so that the end of
// the load gives back in one step also what no structure of it releases. The limit, the reserve for one delete, the wait
// for memory and what the child keeps idle are those of the instance.
internal sealed class MemoryBudget(long limit = long.MaxValue)
{
    // The header of an array on a 64-bit runtime: the object header, the method table and the
    // length, 8 bytes each. The elements follow, and the whole is rounded up to 8 bytes. Measured with
    // GC.GetAllocatedBytesForCurrentThread on .NET 10, x64: a byte[0] takes 24 bytes, a byte[1] 32.
    private const int ArrayHeaderBytes = 24;

    // What the charge holds once the budget is closed, so that a reservation or a release that races the
    // close either lands before it, and is cleared with the charge, or sees the close and changes nothing.
    private const long ClosedCharge = long.MinValue;

    private readonly Lock _gate = new();

    // Of the budget of a load: the budget of its instance. Null in that one, which a master charges directly.
    private readonly MemoryBudget? _instance;

    private long _limit = limit;

    // The charge, or ClosedCharge once the budget is closed.
    private long _charged;

    private long _peak;

    // The wait of one waiter at a time: the child of the instance, or on a master the oldest load that waits
    // for memory (Engine.Children.LoadTurns). The flag is set while the waiter retries or waits, the thread
    // while its own attempt runs, so that the attempt's rollback does not count as a free. Both are written
    // by interlocked operations and read without the lock.
    private int _waiting;

    private int _attemptThread;

    // The bytes the waiter needs before a release counts as a free for it; 0 for a waiter that takes any free.
    private long _wanted;

    // Under _gate: the frees counted while the flag was set, and the signal of the wait.
    private long _frees;

    private TaskCompletionSource? _freed;

    // The arrays released after the reads (docs/design/storage-and-maintenance.md), on a ring of their own,
    // used only under the lock of the writes, the oldest first. The first _afterReadsTagged of them carry
    // their epoch, the others 0. A place an array leaves is cleared, so that the ring keeps no array alive
    // after its release.
    private readonly RetiredQueue<ReplacedArray> _afterReads = new();

    private int _afterReadsTagged;

    // The reserve for one delete (docs/design/storage-and-maintenance.md): the bytes of the headroom it may
    // lend, and the managed id of the thread it is open on, 0 while it is closed. Only that thread opens and
    // closes it; another thread reads 0 or that id, never its own.
    private long _deleteReserve;

    private int _reserveThread;

    // On a child: gives back what it keeps charged only for reuse, the idle pieces of its buffer of transactions
    // (KeepIdle); null elsewhere.
    private Action? _returnIdle;

    private MemoryBudget(MemoryBudget instance)
        : this()
    {
        _instance = instance;
        BeforeArrayRetirement = instance.BeforeArrayRetirement;
    }

    public long Limit => _instance is { } instance ? instance.Limit : Volatile.Read(ref _limit);

    // What is reserved now: native grants with their metadata, held arrays, the headroom and the
    // estimates in flight.
    public long Charged => Volatile.Read(ref _charged) is var charged && charged == ClosedCharge ? 0 : charged;

    // The largest charge since the budget was made or since ResetPeak.
    public long Peak => Volatile.Read(ref _peak);

    // The bytes of small fixed bookkeeping reserved once by ReserveHeadroom.
    public long Headroom { get; private set; }

    // The bytes of a T[length]: the header and the elements, rounded up to 8 bytes.
    public static long ArrayBytes<T>(int length) => (ArrayHeaderBytes + (long)Unsafe.SizeOf<T>() * length + 7) & ~7L;

    // Sets the limit of an instance once its options are known.
    public void Open(long limit) => Volatile.Write(ref _limit, limit);

    // A budget for one load of a child, ended by its Close.
    public MemoryBudget ForLoad() => new(this);

    public void ResetPeak() => Volatile.Write(ref _peak, Charged);

    // Whether the reserve for one delete is open on the thread that asks (OpenReserve).
    public bool IsReserveOpen => Volatile.Read(ref _reserveThread) == Environment.CurrentManagedThreadId;

    // Adds the bytes unless the charge would pass the limit or the budget is closed; nothing is
    // written when it refuses. While the reserve for one delete is open on this thread, the charge may
    // pass the limit by the part of the headroom that is the reserve, and no more (OpenReserve).
    public bool TryReserve(long bytes) => TryReserve(bytes, lendsReserve: true);

    // TryReserve without the reserve for one delete: refused at the limit on every thread. The arena charges a
    // segment so, since the part of the headroom that is the reserve counts no segment: the nodes of a delete
    // take the blocks the arena holds for it (Storage.Arena.HoldNodeBlocks).
    public bool TryReserveWithinLimit(long bytes) => TryReserve(bytes, lendsReserve: false);

    // Sets how a child gives back what the connection to its master keeps idle; null when that connection ends. The
    // action takes only a lock that is held for work in memory, and may be called from any thread.
    public void KeepIdle(Action? returnIdle) => Volatile.Write(ref _returnIdle, returnIdle);

    // TryReserve for a write, a lookup or a lock request of a child, which comes before what the child keeps idle:
    // refused, the child first gives that back (KeepIdle) and the reservation is tried once more. Never called by the
    // owner of the idle pieces itself, which returns them before it waits for memory.
    public bool TryReserveTakingIdle(long bytes, bool lendsReserve = true)
    {
        if (TryReserve(bytes, lendsReserve))
        {
            return true;
        }

        if (Volatile.Read(ref _returnIdle) is not { } returnIdle)
        {
            return false;
        }

        returnIdle();
        return TryReserve(bytes, lendsReserve);
    }

    // TryReserve with the reserve for one delete or within the limit, as lendsReserve says: for a ring of
    // the arrays released after the reads, or of the retirement queue (RetiredQueue).
    public bool TryReserve(long bytes, bool lendsReserve)
    {
        // The instance decides, and has the bytes again when the load has ended meanwhile.
        if (_instance is { } instance && !instance.TryReserve(bytes, lendsReserve))
        {
            return false;
        }

        var charged = Volatile.Read(ref _charged);
        while (true)
        {
            if (charged == ClosedCharge || (bytes > Volatile.Read(ref _limit) - charged && !(lendsReserve && LendsReserve(bytes, charged))))
            {
                _instance?.Release(bytes);
                return false;
            }

            var next = charged + bytes;
            var seen = Interlocked.CompareExchange(ref _charged, next, charged);
            if (seen == charged)
            {
                RaisePeak(next);
                return true;
            }

            charged = seen;
        }
    }

    // TryReserve that refuses with BudgetRefusedException and the limit Memory.
    public void Reserve(long bytes)
    {
        if (!TryReserve(bytes))
        {
            throw new BudgetRefusedException(LatticeLimitEnum.Memory);
        }
    }

    // Subtracts the bytes, then wakes the waiter if one is marked and the release does not
    // come from its own attempt. After close it changes nothing: close cleared the charge, and no
    // decision reads it afterwards.
    public void Release(long bytes)
    {
        // The compare-and-swap is a full fence, so the flag is read after the bytes are free: a child
        // that marks itself and then tries again sees either these bytes or this release's count.
        var charged = Volatile.Read(ref _charged);
        while (true)
        {
            if (charged == ClosedCharge)
            {
                return;
            }

            var seen = Interlocked.CompareExchange(ref _charged, charged - bytes, charged);
            if (seen == charged)
            {
                break;
            }

            charged = seen;
        }

        if (_instance is { } instance)
        {
            instance.Release(bytes);
            return;
        }

        NoteFree(bytesReleased: true);
    }

    // Reserves the bytes of a T[length], then allocates it. An empty array is the shared one and is
    // not charged.
    public T[] Allocate<T>(int length)
    {
        if (length == 0)
        {
            return [];
        }

        var bytes = ArrayBytes<T>(length);
        Reserve(bytes);
        try
        {
            return new T[length];
        }
        catch
        {
            Release(bytes);
            throw;
        }
    }

    // Releases the bytes of an array the caller drops.
    public void Release<T>(T[] array)
    {
        if (array.Length != 0)
        {
            Release(ArrayBytes<T>(array.Length));
        }
    }

    // For a structure no reader holds: reserves the new array of the length given, allocates it,
    // copies the old elements, publishes it in the reference and releases the old one. A refusal
    // leaves the array and the charge as they were.
    public void Grow<T>(ref T[] array, int length)
    {
        var grown = Allocate<T>(length);
        var previous = array;
        previous.AsSpan(0, Math.Min(previous.Length, length)).CopyTo(grown);
        Volatile.Write(ref array, grown);
        Release(previous);
    }

    // Reserves the capacity List<T> takes next for count elements, sets List<T>.Capacity and
    // releases the old capacity. List<T>.Capacity is the length of its one array, and its setter
    // allocates exactly that length (.NET 10).
    public void EnsureCapacity<T>(List<T> list, int count)
    {
        var capacity = list.Capacity;
        if (count <= capacity)
        {
            return;
        }

        var next = Math.Max(count, capacity == 0 ? 4 : (int)Math.Min(2L * capacity, Array.MaxLength));
        var bytes = ArrayBytes<T>(next);
        Reserve(bytes);
        try
        {
            list.Capacity = next;
        }
        catch
        {
            Release(bytes);
            throw;
        }

        if (capacity != 0)
        {
            Release(ArrayBytes<T>(capacity));
        }
    }

    // Under the lock of the writes, before a structure replaces or drops arrays a read may hold: makes room
    // for that many more arrays released after the reads. False when the budget cannot hold
    // the room; room made stays for the next change, or until a look finds the store holding no array.
    public bool TryReserveAfterReads(int count) => TryReserveAfterReads(count, lendsReserve: true);

    // TryReserveAfterReads without the reserve for one delete, as TryReserveWithinLimit: for the growth of the
    // table of segments of the arena, which the part of the headroom that is the reserve does not count.
    public bool TryReserveAfterReadsWithinLimit(int count) => TryReserveAfterReads(count, lendsReserve: false);

    // For a growth of the store, double from at least four until the arrays fit, up to the array limit.
    // Zero means no array can hold the request.
    internal static int AfterReadsCapacity(int capacity, long needed)
    {
        if (needed > Array.MaxLength)
        {
            return 0;
        }

        var length = Math.Max(4, 2L * capacity);
        while (length < needed)
        {
            length *= 2;
        }

        return (int)Math.Min(length, Array.MaxLength);
    }

    // Only the publishing thread reads the store, so the old ring is released at once.
    private bool TryReserveAfterReads(int count, bool lendsReserve)
    {
        var needed = (long)_afterReads.Count + count;
        if (needed <= _afterReads.Capacity)
        {
            return true;
        }

        var length = AfterReadsCapacity(_afterReads.Capacity, needed);
        return length != 0 && _afterReads.TryGrow(length, this, lendsReserve);
    }

    // TryReserveAfterReads that refuses with BudgetRefusedException and the limit Memory.
    public void ReserveAfterReads(int count)
    {
        if (!TryReserveAfterReads(count))
        {
            throw new BudgetRefusedException(LatticeLimitEnum.Memory);
        }
    }

    // Under the lock of the writes, after TryReserveAfterReads: the array the structure replaced keeps
    // its charge until the retirement releases it. An empty array is not charged and is
    // not kept.
    public void ReleaseAfterReads<T>(T[] replaced)
    {
        if (replaced.Length == 0)
        {
            return;
        }

        BeforeArrayRetirement?.Invoke(typeof(T));
        _afterReads.Enqueue(new ReplacedArray(replaced, typeof(T), replaced.Length, ArrayBytes<T>(replaced.Length), Epoch: 0));
    }

    internal Action<Type>? BeforeArrayRetirement { get; init; }

    // For the retirement, under the lock of the writes: whether arrays wait for the reads.
    public bool HasAfterReads => _afterReads.Count != 0;

    // For the retirement, under the lock of the writes: whether the store holds a ring, with arrays that wait
    // or with room alone.
    public bool HasAfterReadsStore => _afterReads.Capacity != 0;

    // For the tests of the engine, under the lock of the writes: the arrays that wait for the reads and the
    // places of the store that keeps them.
    internal (int Count, int Capacity) AfterReadsRoom => (_afterReads.Count, _afterReads.Capacity);

    // For the retirement, under the lock of the writes: the arrays handed over since the last call, the
    // newest of the store, wait for the reads of the epoch given and of those before it; the others keep
    // their epoch and are not touched. Returns how many were tagged and their bytes.
    public (int Arrays, long Bytes) TagAfterReads(long epoch)
    {
        var arrays = _afterReads.Count - _afterReadsTagged;
        var bytes = 0L;
        while (_afterReadsTagged < _afterReads.Count)
        {
            ref var replaced = ref _afterReads[_afterReadsTagged];
            replaced = replaced with { Epoch = epoch };
            bytes += replaced.Bytes;
            _afterReadsTagged++;
        }

        return (arrays, bytes);
    }

    // For the retirement, under the lock of the writes: releases, oldest first, the charge of each tagged
    // array whose epoch is at most the safe epoch given, at most limit of them, lets them go and returns how
    // many. It stops at the first array that a read may still hold, as every array after it is as young or
    // younger. A store left with no array is let go with its charge.
    public int ReleaseAfterReadsUpTo(long safe, int limit)
    {
        var released = 0;
        while (released < limit && _afterReadsTagged != 0 && _afterReads[0].Epoch <= safe)
        {
            Release(_afterReads.Dequeue().Bytes);
            _afterReadsTagged--;
            released++;
        }

        LetGoAfterReadsStore();
        return released;
    }

    // For the retirement, under the lock of the writes, and for the close: lets the store go with its charge
    // when it holds no array, so that room made for a change that handed nothing over is not kept (see the
    // class). A later hand-over makes room again first.
    public void LetGoAfterReadsStore() => _afterReads.TrimWhenEmpty(this);

    // For the close, once no read is inside: releases every array that waits, and lets the store go.
    public void ReleaseAllAfterReads()
    {
        for (var index = 0; index < _afterReads.Count; index++)
        {
            Release(_afterReads[index].Bytes);
        }

        _afterReads.Clear();
        _afterReadsTagged = 0;
        LetGoAfterReadsStore();
    }

    // Adds the store and the arrays that wait, under the owner given.
    public void ReportAfterReads(List<HeldArray> held, string owner)
    {
        if (_afterReads.Capacity != 0)
        {
            held.Add(new HeldArray(owner, typeof(ReplacedArray), _afterReads.Capacity));
        }

        for (var index = 0; index < _afterReads.Count; index++)
        {
            var replaced = _afterReads[index];
            held.Add(new HeldArray(owner, replaced.ElementType, replaced.Length));
        }
    }

    // Reserves the headroom once and makes it the figure Headroom. Of those bytes, deleteReserve are the
    // reserve for one delete, which no structure takes: the budget lends them only while the reserve is open
    // (OpenReserve).
    public void ReserveHeadroom(long bytes, long deleteReserve)
    {
        Debug.Assert(deleteReserve >= 0 && deleteReserve <= bytes, "The reserve for one delete is a part of the headroom.");

        Reserve(bytes);
        Headroom = bytes;
        _deleteReserve = deleteReserve;
    }

    // The part of the headroom that is the reserve for one delete.
    public long DeleteReserve => _deleteReserve;

    // Under the lock of the writes, when a delete can take more than before (Engine.Entities.DeleteDemand): the reserve for one
    // delete grows by the bytes given, charged within the limit. False, with nothing changed, when they do not fit.
    public bool TryRaiseDeleteReserve(long bytes)
    {
        if (!TryReserveWithinLimit(bytes))
        {
            return false;
        }

        Headroom += bytes;
        _deleteReserve += bytes;

        return true;
    }

    // Takes back a raise that the write or the open it was made for does not go on with.
    public void LowerDeleteReserve(long bytes)
    {
        Headroom -= bytes;
        _deleteReserve -= bytes;
        Release(bytes);
    }

    // For a child whose master has other leaderships than the headroom was reserved for: reserves what they take more, or
    // releases what they take less. BudgetRefusedException, with nothing changed, when the budget cannot hold them.
    public void ChangeHeadroom(long difference)
    {
        if (difference > 0)
        {
            Reserve(difference);
        }
        else if (difference < 0)
        {
            Release(-difference);
        }

        Headroom += difference;
    }

    // Opens the reserve for one delete on this thread until CloseReserve (docs/design/write-path.md, "The refusal";
    // on a child, Child.Forwarding.DeleteReserve): a reservation the limit refuses is made when it fits the limit and
    // the reserve. The bytes lent are charged, so the charge and Peak may exceed the limit by the reserve at most.
    public void OpenReserve() => Volatile.Write(ref _reserveThread, Environment.CurrentManagedThreadId);

    // Closes the reserve for one delete, in a finally after its try: from here on this thread is refused at
    // the limit too.
    public void CloseReserve() => Volatile.Write(ref _reserveThread, 0);

    // The wait of one waiter at a time (see _waiting). Sets the waiter's flag and the thread of its next attempt
    // with an interlocked write and returns a ticket, the count of frees so far. Any free wakes a child that
    // waits to apply; for a waiter that wants bytes, a load or a piece of a forwarded request on a master, a
    // release counts a free only when they then fit under the limit, and a slot made reusable without bytes none.
    public long BeginRetry(long wanted = 0)
    {
        Interlocked.Exchange(ref _wanted, wanted);
        Interlocked.Exchange(ref _attemptThread, Environment.CurrentManagedThreadId);
        Interlocked.Exchange(ref _waiting, 1);
        lock (_gate)
        {
            return _frees;
        }
    }

    // For the tests of the engine: the frees counted for the waiter so far, and whether a waiter is marked.
    internal long Frees
    {
        get
        {
            lock (_gate)
            {
                return _frees;
            }
        }
    }

    internal bool HasWaiter => Volatile.Read(ref _waiting) != 0;

    // Clears the thread of the attempt; called in a finally after the attempt.
    public void EndRetry() => Interlocked.Exchange(ref _attemptThread, 0);

    // Completes at the first free counted after the ticket, or at close.
    public Task WhenFreedAfter(long ticket)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _charged) == ClosedCharge || _frees > ticket)
            {
                return Task.CompletedTask;
            }

            _freed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _freed.Task;
        }
    }

    // Clears the waiter's flag; called in a finally when the wait ends.
    public void EndWait() => Interlocked.Exchange(ref _waiting, 0);

    // Called where a native slot or a root slot becomes reusable without a release of bytes.
    public void NoteReusable() => (_instance ?? this).NoteFree(bytesReleased: false);

    // Counts a free for the waiter, unless none waits, the call comes from its own attempt, or the waiter needs
    // bytes this does not leave room for (BeginRetry).
    private void NoteFree(bool bytesReleased)
    {
        if (Volatile.Read(ref _waiting) == 0 || Volatile.Read(ref _attemptThread) == Environment.CurrentManagedThreadId)
        {
            return;
        }

        var wanted = Volatile.Read(ref _wanted);
        if (wanted != 0 && !(bytesReleased && Fits(wanted)))
        {
            return;
        }

        lock (_gate)
        {
            _frees++;
            _freed?.TrySetResult();
            _freed = null;
        }
    }

    // Ends admission, completes the wait and clears the charge: the charge reads 0 from now on. The budget of a load
    // gives its charge back to its instance.
    public void Close()
    {
        var charged = Interlocked.Exchange(ref _charged, ClosedCharge);
        if (_instance is { } instance && charged != ClosedCharge)
        {
            instance.Release(charged);
            return;
        }

        lock (_gate)
        {
            _freed?.TrySetResult();
            _freed = null;
        }
    }

    // In the branch of TryReserve that would refuse: whether the reserve for one delete is open on this thread
    // and the bytes fit the limit and the reserve beside the charge given. Written as a difference, so that an
    // unlimited budget does not overflow.
    private bool LendsReserve(long bytes, long charged) =>
        IsReserveOpen && bytes - _deleteReserve <= Volatile.Read(ref _limit) - charged;

    // Whether the bytes fit under the limit beside the charge now; a closed budget wakes its waiter.
    private bool Fits(long bytes)
    {
        var charged = Volatile.Read(ref _charged);

        return charged == ClosedCharge || bytes <= Volatile.Read(ref _limit) - charged;
    }

    private void RaisePeak(long charged)
    {
        var peak = Volatile.Read(ref _peak);
        while (charged > peak)
        {
            var seen = Interlocked.CompareExchange(ref _peak, charged, peak);
            if (seen == peak)
            {
                return;
            }

            peak = seen;
        }
    }
}
