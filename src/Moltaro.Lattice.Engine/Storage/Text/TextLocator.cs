using System.Diagnostics;
using System.Numerics;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Storage.Text;

// An ID selects an immutable leaf mapping, then one acquired address.
// Native epochs protect the address. The managed local keeps that particular
// leaf alive through the load. No retired leaf list holds pages for other readers.
// The two arrays of a leaf are charged as docs/design/storage-and-maintenance.md,
// "The memory budget", says, and released at once when the leaf is replaced or
// dropped: a reader that still holds the old leaf keeps it through the collector,
// not through the engine, and the headroom holds one such leaf for every slot of
// reads (HeldByOneRead). Bounded maintenance trims an emptied leaf.
internal sealed class TextLocator(MemoryBudget budget)
{
    public const uint MostId = int.MaxValue;
    private readonly MemoryBudget _budget = budget;
    private readonly TextPages<Leaf> _pages = new(budget);
    private uint _trimFrom;
    private bool _trimming;

    // A leaf maps the IDs of one page.
    private const int LeafIds = 64;

    // The object of a leaf on a 64-bit runtime: a header and a method table, 16 bytes, two references and
    // two masks, 32 bytes. The budget charges a leaf by its arrays; only HeldByOneRead needs its object.
    private const int LeafObjectBytes = 48;

    // What one read can hold of the locator after the charge of it was released: the largest leaf, its
    // object and its arrays for 64 IDs, that a change replaced, and the branch of the pages it read that
    // leaf through, which a change dropped (ReplaceCharged, TextPages.Set). 864 and 312 bytes, 1,176
    // together; the headroom holds it once for each slot of the protection of reads (Engine.Headroom).
    public static long HeldByOneRead => LeafObjectBytes + LeafArrayBytes(LeafIds) + TextPages<Leaf>.DroppedBranchBytes;

    public ArenaAddress Address(uint id)
    {
        var leaf = _pages.Get(id >> 6)!;
        var packed = (ulong)Volatile.Read(ref leaf.Addresses[leaf.IndexOf(id)]);
        return new ArenaAddress((uint)(packed >> 32), (uint)packed);
    }

    public int Ordinal(uint id)
    {
        if (id is 0 or > MostId)
        {
            return -1;
        }

        var leaf = _pages.Get(id >> 6);
        var bit = Bit(id);
        return leaf is not null && (leaf.Taken & bit) != 0 ? leaf.Ordinals[leaf.IndexOf(id)] : -1;
    }

    public bool TryTake(out uint id)
    {
        id = 0;
        if (_pages.IsFull)
        {
            return false;
        }

        var page = _pages.FirstNonFull();
        var reserved = page == 0 ? 1UL : 0;
        var leaf = _pages.Get(page);
        var taken = leaf?.Taken ?? 0;
        var low = BitOperations.TrailingZeroCount(~(taken | reserved));
        if (!TryIdAt(page, low, out id))
        {
            return false;
        }

        var bit = 1UL << low;
        var next = taken | bit;

        if (leaf is null || (leaf.Allocated & bit) == 0)
        {
            var expanded = Copy(leaf, next);
            ReplaceCharged(page, leaf, expanded);
            leaf = expanded;
        }
        else
        {
            leaf.Taken = next;
            _pages.Set(page, leaf, (next | reserved) == ulong.MaxValue);
        }

        leaf.Ordinals[leaf.IndexOf(id)] = -1;
        return true;
    }

    public static bool TryIdAt(uint page, int cell, out uint id)
    {
        if (page > (MostId >> 6) || (uint)cell >= 64)
        {
            id = 0;
            return false;
        }

        id = (page << 6) | (uint)cell;
        return id != 0;
    }

    public void SetOrdinal(uint id, int ordinal)
    {
        var leaf = _pages.Get(id >> 6)!;
        leaf.Ordinals[leaf.IndexOf(id)] = ordinal;
    }

    public void SetAddress(uint id, ArenaAddress address)
    {
        var leaf = _pages.Get(id >> 6)!;
        Volatile.Write(ref leaf.Addresses[leaf.IndexOf(id)], (long)address.Value);
    }

    // Gives the ID back. A leaf left with no ID is dropped, unless the return unwinds a preparation
    // that was refused or cancelled: then the leaf stays, and maintenance trims it later.
    public void Return(uint id, bool keepsLeaf = false)
    {
        var page = id >> 6;
        var leaf = _pages.Get(page)!;
        var slot = leaf.IndexOf(id);
        leaf.Taken &= ~Bit(id);
        leaf.Ordinals[slot] = -1;
        Volatile.Write(ref leaf.Addresses[slot], 0);
        if (leaf.Taken == 0 && !keepsLeaf)
        {
            ReplaceCharged(page, leaf, null);
            return;
        }

        _pages.Set(page, leaf);
        if (leaf.Capacity > CapacityFor(leaf.Taken))
        {
            _trimFrom = _trimming ? Math.Min(_trimFrom, page) : page;
            _trimming = true;
        }
    }

    public bool TrimOne()
    {
        if (!_trimming)
        {
            return false;
        }

        if (!_pages.TryNext(_trimFrom, out var page, out var old))
        {
            _trimming = false;
            return false;
        }

        if (old.Taken == 0)
        {
            ReplaceCharged(page, old, null);
        }
        else if (old.Capacity > CapacityFor(old.Taken))
        {
            ReplaceCharged(page, old, Copy(old, old.Taken));
        }

        _trimFrom = page + 1;
        return true;
    }

    // For the tests of the engine: the leaf that maps the ID while the ID is taken, null otherwise.
    public Leaf? LeafOf(uint id)
    {
        var leaf = _pages.Get(id >> 6);
        return leaf is not null && (leaf.Taken & Bit(id)) != 0 ? leaf : null;
    }

    // Puts the new leaf, charged by Copy, in place of the old one and releases the old one's arrays.
    // A refusal of the branches the change needs releases the new leaf and changes nothing.
    private void ReplaceCharged(uint page, Leaf? old, Leaf? current)
    {
        var reserved = page == 0 ? 1UL : 0;
        try
        {
            _pages.Set(page, current, current is not null && (current.Taken | reserved) == ulong.MaxValue);
        }
        catch
        {
            if (current is not null)
            {
                _budget.Release(LeafArrayBytes(current.Capacity));
            }

            throw;
        }

        // Released at once, though a read may still hold the old leaf, unlike a replaced directory
        // (MemoryBudget.ReleaseAfterReads): a leaf is copied whenever its IDs outgrow it or leave it half
        // empty, so a retirement for each would add work to the writes that take or free texts. A read
        // holds at most one replaced leaf and one dropped branch at a time, as locals of its lookup, and
        // the headroom holds one of each for every slot of the protection of reads (HeldByOneRead,
        // docs/design/storage-and-maintenance.md, "The memory budget").
        if (old is not null)
        {
            _budget.Release(LeafArrayBytes(old.Capacity));
        }
    }

    // Adds the two arrays of each leaf and the branches of the pages to held, when it is given, and returns
    // the bytes the budget charges for them.
    public long ReportHeld(List<HeldArray>? held)
    {
        var bytes = 0L;
        for (var cursor = 0u; _pages.TryNext(cursor, out var page, out var leaf); cursor = page + 1)
        {
            bytes += HeldArray.Report<long>(held, nameof(TextTable), leaf.Capacity);
            bytes += HeldArray.Report<int>(held, nameof(TextTable), leaf.Capacity);
        }

        return bytes + _pages.ReportHeld(held);
    }

    private static long LeafArrayBytes(int capacity) => MemoryBudget.ArrayBytes<long>(capacity) + MemoryBudget.ArrayBytes<int>(capacity);

    // A leaf for the taken IDs, its arrays charged before it is made.
    private Leaf Copy(Leaf? old, ulong taken)
    {
        var capacity = CapacityFor(taken);
        var allocated = taken;
        while (BitOperations.PopCount(allocated) < capacity)
        {
            allocated |= 1UL << BitOperations.TrailingZeroCount(~allocated);
        }

        var bytes = LeafArrayBytes(capacity);
        _budget.Reserve(bytes);
        Leaf expanded;
        try
        {
            expanded = new Leaf(allocated, taken, capacity);
        }
        catch
        {
            _budget.Release(bytes);
            throw;
        }
        var carried = taken & (old?.Taken ?? 0);
        while (carried != 0)
        {
            var low = (uint)BitOperations.TrailingZeroCount(carried);
            var previous = old!.IndexOf(low);
            var next = expanded.IndexOf(low);
            expanded.Addresses[next] = old.Addresses[previous];
            expanded.Ordinals[next] = old.Ordinals[previous];
            carried &= carried - 1;
        }

        return expanded;
    }

    private static int CapacityFor(ulong taken) => (int)BitOperations.RoundUpToPowerOf2((uint)BitOperations.PopCount(taken));

    private static ulong Bit(uint id) => 1UL << (int)(id & 63);

    internal sealed class Leaf(ulong allocated, ulong taken, int capacity)
    {
        public readonly long[] Addresses = new long[capacity];
        public readonly int[] Ordinals = new int[capacity];
        public readonly ulong Allocated = allocated;
        public ulong Taken = taken;

        public int Capacity => Addresses.Length;

        public int IndexOf(uint id)
        {
            var bit = Bit(id);
            Debug.Assert((Allocated & bit) != 0);
            return BitOperations.PopCount(Allocated & (bit - 1));
        }
    }
}
