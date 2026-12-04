using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.Storage.Budgeting;

// The memory budget of one instance, charged by structure (docs/decisions/write-admission.md, Q14;
// milestone contract, "Initial bounded settings"). Every instance has one, never null; a structure
// made alone in a test takes an unlimited one.
//
// What it charges, and when, is the rule of docs/design/storage-and-maintenance.md, "The memory
// budget": native segments with their metadata, the arrays that grow with the data, one headroom and
// the estimates of the write units.
//
// The arrays released after the reads. An array that a read may hold, which a structure replaced by a
// copy or dropped (a directory grown larger, a leaf of the text locator or a branch of its pages), is
// handed over here (ReleaseAfterReads) and keeps its charge until the retirement of the database
// releases it, once no read that could hold it is inside (Engine.Protection.RetiredMemory). The store
// keeps them first in, first out, as the retirement queue keeps what it retired: the retirement tags
// the arrays handed over since it last tagged with the epoch of the moment (TagAfterReads), so the
// epochs rise from the oldest array to the newest, and it releases from the oldest while its epoch is
// safe (ReleaseAfterReadsUpTo). Each array is tagged once and released once; neither step touches an
// array that waits for a later one. The store is a ring charged by its bytes before it grows; room is
// made in it before the structure changes (TryReserveAfterReads), so the hand-over allocates nothing
// and cannot fail. When the retirement finds the store holding no array, emptied by a release or
// holding only room made for a change that handed nothing over, it lets the store go with its charge
// (LetGoAfterReadsStore), and so does the close, so that nothing is charged at rest for nothing. Only
// the thread that holds the lock of the writes uses the store.
//
// The reserve for one delete. A part of the headroom of a master that no structure takes, which the budget
// lends beyond its limit to the publishing thread for the one try of a single delete that its resolution
// refused for memory, and to nothing else (OpenReserve; docs/decisions/write-admission.md, "Master writes
// under memory pressure"). It lends nothing to a segment of the arena or to the growth of its table of
// segments, which the part does not count (TryReserveWithinLimit, TryReserveAfterReadsWithinLimit). It is
// whole again once the delete has ended and released its charge.
//
// What protects its state. The charge is one counter changed by compare-and-swap: a reservation
// never passes the limit, but by the reserve for one delete on the thread it is open on, a release
// subtracts, and close replaces the counter by a closed mark, so that neither changes it after close.
// The lock is taken only by the waiting child and by a release that finds the child's flag set, and it
// protects the count of frees and the signal of the wait. No lock is held across an allocation, I/O or
// a wait.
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

    private long _limit = limit;

    // The charge, or ClosedCharge once the budget is closed.
    private long _charged;

    private long _peak;

    // The wait of the one child of the instance (see the class). The flag is set while the
    // child retries or waits, the thread while its own attempt runs, so that the attempt's rollback
    // does not count as a free. Both are written by interlocked operations and read without the lock.
    private int _waiting;

    private int _attemptThread;

    // Under _gate: the frees counted while the flag was set, and the signal of the wait.
    private long _frees;

    private TaskCompletionSource? _freed;

    // The arrays released after the reads (see the class), on a ring: _afterReadsCount of them from
    // _afterReadsHead, the oldest first, wrapping at the end of the ring. The first _afterReadsTagged of them
    // carry their epoch, the others 0. A place an array leaves is cleared, so that the ring keeps no array
    // alive after its release.
    private ReplacedArray[] _afterReads = [];

    private int _afterReadsHead;

    private int _afterReadsCount;

    private int _afterReadsTagged;

    // The reserve for one delete (see the class): the bytes of the headroom it may lend, and the managed id of
    // the thread it is open on, 0 while it is closed. Only that thread opens and closes it; another thread
    // reads 0 or that id, never its own.
    private long _deleteReserve;

    private int _reserveThread;

    public long Limit => Volatile.Read(ref _limit);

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

    private bool TryReserve(long bytes, bool lendsReserve)
    {
        var charged = Volatile.Read(ref _charged);
        while (true)
        {
            if (charged == ClosedCharge || (bytes > Volatile.Read(ref _limit) - charged && !(lendsReserve && LendsReserve(bytes, charged))))
            {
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

    // Subtracts the bytes, then wakes the waiting child if one is marked and the release does not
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

        NoteReusable();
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
    // for that many more arrays released after the reads (see the class). False when the budget cannot hold
    // the room; room made stays for the next change, or until a look finds the store holding no array.
    public bool TryReserveAfterReads(int count) => TryReserveAfterReads(count, lendsReserve: true);

    // TryReserveAfterReads without the reserve for one delete, as TryReserveWithinLimit: for the growth of the
    // table of segments of the arena, which the part of the headroom that is the reserve does not count.
    public bool TryReserveAfterReadsWithinLimit(int count) => TryReserveAfterReads(count, lendsReserve: false);

    private bool TryReserveAfterReads(int count, bool lendsReserve)
    {
        if (_afterReadsCount + count <= _afterReads.Length)
        {
            return true;
        }

        var length = Math.Max(4, 2 * _afterReads.Length);
        while (length < _afterReadsCount + count)
        {
            length *= 2;
        }

        var bytes = ArrayBytes<ReplacedArray>(length);
        if (!TryReserve(bytes, lendsReserve))
        {
            return false;
        }

        ReplacedArray[] grown;
        try
        {
            grown = new ReplacedArray[length];
        }
        catch
        {
            Release(bytes);
            throw;
        }

        // Only the writer reads the store, so the old one is released at once. The arrays keep their order.
        for (var index = 0; index < _afterReadsCount; index++)
        {
            grown[index] = AfterRead(index);
        }

        Release(_afterReads);
        _afterReads = grown;
        _afterReadsHead = 0;
        return true;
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
    // its charge until the retirement releases it (see the class). An empty array is not charged and is
    // not kept.
    public void ReleaseAfterReads<T>(T[] replaced)
    {
        if (replaced.Length == 0)
        {
            return;
        }

        Debug.Assert(_afterReadsCount < _afterReads.Length, "An array is handed over only into the room made for it.");
        AfterRead(_afterReadsCount) = new ReplacedArray(replaced, typeof(T), replaced.Length, ArrayBytes<T>(replaced.Length), Epoch: 0);
        _afterReadsCount++;
    }

    // For the retirement, under the lock of the writes: whether arrays wait for the reads.
    public bool HasAfterReads => _afterReadsCount != 0;

    // For the retirement, under the lock of the writes: whether the store holds a ring, with arrays that wait
    // or with room alone.
    public bool HasAfterReadsStore => _afterReads.Length != 0;

    // For the tests of the engine, under the lock of the writes: the arrays that wait for the reads and the
    // places of the store that keeps them.
    internal (int Count, int Capacity) AfterReadsRoom => (_afterReadsCount, _afterReads.Length);

    // For the retirement, under the lock of the writes: the arrays handed over since the last call, the
    // newest of the store, wait for the reads of the epoch given and of those before it; the others keep
    // their epoch and are not touched. Returns how many were tagged and their bytes.
    public (int Arrays, long Bytes) TagAfterReads(long epoch)
    {
        var arrays = _afterReadsCount - _afterReadsTagged;
        var bytes = 0L;
        while (_afterReadsTagged < _afterReadsCount)
        {
            ref var replaced = ref AfterRead(_afterReadsTagged);
            replaced = replaced with { Epoch = epoch };
            bytes += replaced.Bytes;
            _afterReadsTagged++;
        }

        return (arrays, bytes);
    }

    // For the retirement, under the lock of the writes: releases, oldest first, the charge of each tagged
    // array whose epoch is at most the safe epoch given, at most limit of them, lets them go and returns how
    // many. It stops at the first array that a read may still hold, as every array after it is as young or
    // younger. A store left with no array is let go with its charge (see the class).
    public int ReleaseAfterReadsUpTo(long safe, int limit)
    {
        var released = 0;
        while (released < limit && _afterReadsTagged != 0 && AfterRead(0).Epoch <= safe)
        {
            Release(AfterRead(0).Bytes);
            AfterRead(0) = default;
            _afterReadsHead = (_afterReadsHead + 1) % _afterReads.Length;
            _afterReadsCount--;
            _afterReadsTagged--;
            released++;
        }

        LetGoAfterReadsStore();
        return released;
    }

    // For the retirement, under the lock of the writes, and for the close: lets the store go with its charge
    // when it holds no array, so that room made for a change that handed nothing over is not kept (see the
    // class). A later hand-over makes room again first.
    public void LetGoAfterReadsStore()
    {
        if (_afterReadsCount != 0 || _afterReads.Length == 0)
        {
            return;
        }

        Release(_afterReads);
        _afterReads = [];
        _afterReadsHead = 0;
    }

    // For the close, once no read is inside: releases every array that waits, and lets the store go.
    public void ReleaseAllAfterReads()
    {
        for (var index = 0; index < _afterReadsCount; index++)
        {
            Release(AfterRead(index).Bytes);
            AfterRead(index) = default;
        }

        _afterReadsCount = 0;
        _afterReadsTagged = 0;
        LetGoAfterReadsStore();
    }

    // Adds the store and the arrays that wait, under the owner given.
    public void ReportAfterReads(List<HeldArray> held, string owner)
    {
        if (_afterReads.Length != 0)
        {
            held.Add(new HeldArray(owner, typeof(ReplacedArray), _afterReads.Length));
        }

        for (var index = 0; index < _afterReadsCount; index++)
        {
            var replaced = AfterRead(index);
            held.Add(new HeldArray(owner, replaced.ElementType, replaced.Length));
        }
    }

    // The array of the store that many places after the oldest.
    private ref ReplacedArray AfterRead(int index) => ref _afterReads[(_afterReadsHead + index) % _afterReads.Length];

    // Reserves the headroom once and makes it the figure Headroom. Of those bytes, deleteReserve are the
    // reserve for one delete, which no structure takes: the budget lends them only while the reserve is open
    // (OpenReserve), none on a child.
    public void ReserveHeadroom(long bytes, long deleteReserve)
    {
        Debug.Assert(deleteReserve >= 0 && deleteReserve <= bytes, "The reserve for one delete is a part of the headroom.");

        Reserve(bytes);
        Headroom = bytes;
        _deleteReserve = deleteReserve;
    }

    // For the publishing thread, under the lock of the writes, for the one try of a single delete that the
    // last ordinary try of its resolution refused for memory (docs/design/write-path.md, "The refusal"):
    // until CloseReserve, a reservation of this thread that the limit refuses is made when the charge stays
    // within the limit and the part of the headroom that is the reserve. Every other thread is refused as
    // before. The bytes lent are charged as any other, so the charge and Peak may read above the limit by
    // the part at most; the part is in the headroom, which no structure takes, so what the structures hold
    // stays within the limit. Nothing waits, and a closed budget still refuses.
    public void OpenReserve() => Volatile.Write(ref _reserveThread, Environment.CurrentManagedThreadId);

    // Closes the reserve for one delete, in a finally after its try: from here on this thread is refused at
    // the limit too.
    public void CloseReserve() => Volatile.Write(ref _reserveThread, 0);

    // The wait of the one child of the instance. Sets the waiter's flag and the thread of its next
    // attempt with an interlocked write and returns a ticket, the count of frees so far.
    public long BeginRetry()
    {
        Interlocked.Exchange(ref _attemptThread, Environment.CurrentManagedThreadId);
        Interlocked.Exchange(ref _waiting, 1);
        lock (_gate)
        {
            return _frees;
        }
    }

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

    // Called where a native slot or a root slot becomes reusable without a release of bytes, and by
    // every release: counts a free for the waiting child, unless no child waits or the call comes
    // from the child's own attempt.
    public void NoteReusable()
    {
        if (Volatile.Read(ref _waiting) == 0 || Volatile.Read(ref _attemptThread) == Environment.CurrentManagedThreadId)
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

    // Ends admission, completes the wait and clears the charge: the charge reads 0 from now on.
    public void Close()
    {
        Interlocked.Exchange(ref _charged, ClosedCharge);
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
