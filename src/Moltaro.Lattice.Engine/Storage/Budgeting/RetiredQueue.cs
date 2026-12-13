namespace Moltaro.Lattice.Storage.Budgeting;

// A first-in, first-out ring of items that wait for the reads, charged to the budget by its bytes when it
// grows (docs/design/storage-and-maintenance.md, "The memory budget"): the retirement queue of
// Engine.Protection.RetiredMemory and the store of the arrays released after the reads of MemoryBudget. Room
// made before a change lets the change enqueue without allocating. Only the thread that holds the lock of
// the writes uses it; it takes no lock. The items are value types, so that the code of each ring is its own.
//
// The items are _ring[_head] up to Count places on, wrapping at the end of the ring. A growth copies them in
// their order to the start of the new ring. A place an item leaves is cleared, so that the ring keeps no
// owner of a freed thing alive. Each owner keeps its own policy of growth and trim. The retirement queue
// grows by doubling (EnsureRoom), keeps its ring while it is empty and gives back a growth the reserve for
// one delete may have paid: it goes back to the length it had before once it is empty (ReturnLentGrowth),
// and the reserve is whole again. The store of the budget sizes its own growth (TryGrow) and lets its ring
// go once it is empty (TrimWhenEmpty). Only the retirement queue uses EnsureRoom with the most it charges
// (MostGrowthBytes), ReturnLentGrowth with the length kept before the reserve opens (_lengthBeforeReserve),
// Peek and ReportHeld; only the store calls TryGrow itself, which EnsureRoom calls too. Both use the rest,
// TrimWhenEmpty included.
internal sealed class RetiredQueue<T>
    where T : struct
{
    private T[] _ring = [];

    private int _head;

    // The length of the ring before its first growth while the reserve for one delete was open, -1 when it
    // has not grown so since it last went back (ReturnLentGrowth).
    private int _lengthBeforeReserve = -1;

    public int Count { get; private set; }

    // The length of the ring: the items it holds without growing.
    public int Capacity => _ring.Length;

    // The position in a nonempty ring, even when the head and the offset add up to more than Int32.MaxValue.
    internal static int RingIndex(int head, int offset, int capacity) => (int)(((long)head + offset) % capacity);

    // The item that many places after the head.
    public ref T this[int index] => ref _ring[RingIndex(_head, index, _ring.Length)];

    // Under the room made: adds the item at the tail without allocating.
    public void Enqueue(T item)
    {
        // A full ring wraps onto its live head. The replacement can already
        // be visible, so this cannot be handled as a refusal for capacity.
        if (Count >= _ring.Length)
        {
            throw new RetirementInvariantException();
        }

        _ring[RingIndex(_head, Count, _ring.Length)] = item;
        Count++;
    }

    // The item at the head, which the queue keeps.
    public T Peek() => _ring[_head];

    // Removes the item at the head and returns it.
    public T Dequeue()
    {
        var item = _ring[_head];
        _ring[_head] = default;
        _head = (_head + 1) % _ring.Length;
        Count--;
        return item;
    }

    // For a growth of the retirement queue, take the larger of the request and a doubling, starting at four.
    // Zero means no array can hold the request.
    internal static int GrowthCapacity(int capacity, long needed)
    {
        if (needed > Array.MaxLength)
        {
            return 0;
        }

        var length = Math.Max(needed, capacity == 0 ? 4 : 2L * capacity);
        return (int)Math.Min(length, Array.MaxLength);
    }

    // For the retirement queue: grows the ring by doubling, charged before it is allocated, so that it holds
    // count items in all; the items keep their order. A refusal of the budget, BudgetRefusedException, leaves
    // the ring and its items as they were.
    public void EnsureRoom(long count, MemoryBudget budget)
    {
        var previous = _ring.Length;
        if (count <= previous)
        {
            return;
        }

        var length = GrowthCapacity(previous, count);
        if (length == 0 || !TryGrow(length, budget, lendsReserve: true))
        {
            throw new BudgetRefusedException(LatticeLimitEnum.Memory);
        }

        if (budget.IsReserveOpen && _lengthBeforeReserve < 0)
        {
            _lengthBeforeReserve = previous;
        }
    }

    // For the retirement queue: the most bytes EnsureRoom charges at once while it grows the ring, by any
    // number of steps, up to count items or the array limit. Both arrays are largest when the old ring falls short
    // by just one place. Up to four places the only growth is from an empty ring.
    public static long MostGrowthBytes(long count)
    {
        var places = (int)Math.Min(count, Array.MaxLength);
        var previous = places > 4 ? places - 1 : 0;
        var grown = MemoryBudget.ArrayBytes<T>(GrowthCapacity(previous, places));
        var replaced = previous == 0 ? 0 : MemoryBudget.ArrayBytes<T>(previous);

        return grown + replaced;
    }

    // Grows the ring to the length given, more than it has, charged before it is allocated, with the reserve
    // for one delete or within the limit (MemoryBudget.TryReserve); the items keep their order. False when the
    // budget refuses, with the ring and its items as they were.
    public bool TryGrow(int length, MemoryBudget budget, bool lendsReserve)
    {
        var bytes = MemoryBudget.ArrayBytes<T>(length);
        if (!budget.TryReserve(bytes, lendsReserve))
        {
            return false;
        }

        T[] grown;
        try
        {
            grown = new T[length];
        }
        catch
        {
            budget.Release(bytes);
            throw;
        }

        for (var index = 0; index < Count; index++)
        {
            grown[index] = this[index];
        }

        var previous = _ring;
        _ring = grown;
        _head = 0;
        budget.Release(previous);
        return true;
    }

    // When the queue holds nothing: releases its ring with its charge.
    public void TrimWhenEmpty(MemoryBudget budget)
    {
        if (Count != 0)
        {
            return;
        }

        budget.Release(_ring);
        _ring = [];
        _head = 0;
        _lengthBeforeReserve = -1;
    }

    // For the retirement queue, when it holds nothing, after a growth while the reserve for one delete was
    // open: the ring goes back to the length it had before, released first, so that the bytes the reserve lent
    // to the growth are free again. A refusal of the budget, or an OutOfMemoryException, leaves the queue
    // without a ring, which grows again before a publication when retiring needs it (EnsureRoom).
    public void ReturnLentGrowth(MemoryBudget budget)
    {
        if (_lengthBeforeReserve < 0 || Count != 0)
        {
            return;
        }

        var length = _lengthBeforeReserve;

        TrimWhenEmpty(budget);

        try
        {
            _ring = budget.Allocate<T>(length);
        }
        catch (Exception exception) when (exception is OutOfMemoryException or BudgetRefusedException)
        {
            // The ring stays empty; see the method.
        }
    }

    // Forgets every item and keeps the ring, at the close.
    public void Clear()
    {
        Array.Clear(_ring);
        _head = 0;
        Count = 0;
    }

    // For the retirement queue: adds its ring under its own name.
    public void ReportHeld(List<HeldArray> held)
    {
        if (_ring.Length != 0)
        {
            held.Add(new HeldArray(nameof(RetiredQueue<>), typeof(T), _ring.Length));
        }
    }
}
