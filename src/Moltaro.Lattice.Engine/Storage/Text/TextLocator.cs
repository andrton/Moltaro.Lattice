using System.Diagnostics;
using System.Numerics;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Storage.Text;

// An ID selects an immutable leaf mapping, then one acquired address.
// Native epochs protect the address. The managed local keeps that particular
// leaf alive through the load. The two arrays of a leaf and the array of each
// branch of its pages are charged as docs/design/storage-and-maintenance.md,
// "The memory budget", says.
//
// A read may still hold a leaf that a change replaced by a copy or dropped, and
// the branches a change dropped: a branch the root collapses past keeps its first
// child, so that a read walking the old root still finds its page, and reaches
// every branch the collapse dropped. Their arrays keep their charge until the
// reads that could hold them have left (MemoryBudget.ReleaseAfterReads), and room
// for them is made before the change, so that it cannot fail halfway. Only what a
// read could reach waits: a read resolves an ID only from a published root or
// index entry, and the texts it names are published first (Reach), so a leaf made
// on a page that had none, and its copies until a text of the page is published,
// are released at once.
//
// Only the changes that may be refused replace or drop a leaf: taking an ID for a
// write and bounded maintenance. Giving an ID back keeps its leaf, even an emptied
// one, because it runs where a text is freed, which allocates nothing and cannot
// be refused; bounded maintenance trims or drops that leaf later (TrimOne).
//
// A leaf grows to the smallest power of two its IDs fit, and is trimmed only once
// its IDs fall to a quarter of it, to half, as a dynamic table contracts (Cormen et
// al., Introduction to Algorithms, section 17.4): between the two its capacity
// stays, so IDs taken and given back around a power of two do not copy it back and
// forth between two sizes.
internal sealed class TextLocator(Arena arena)
{
    public const uint MostId = int.MaxValue;
    private readonly MemoryBudget _budget = arena.Budget;
    private readonly TextPages<Leaf> _pages = new(arena.Budget, walkedByReads: true);

    // Only the assertion that a leaf released at once maps no published text reads the arena.
    private readonly Arena _arena = arena;
    private uint _trimFrom;
    private bool _trimming;

    // A leaf is two arrays, each handed over on its own when the leaf is replaced or dropped.
    private const int LeafArrays = 2;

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
            var expanded = Copy(leaf, next, CapacityFor(next));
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

    // Gives the ID back. The leaf stays, also when it is left with no ID, and maintenance trims or drops it
    // later (see the class): this replaces no leaf, changes no branch and allocates nothing.
    public void Return(uint id)
    {
        var page = id >> 6;
        var leaf = _pages.Get(page)!;
        var slot = leaf.IndexOf(id);
        leaf.Taken &= ~Bit(id);
        leaf.Ordinals[slot] = -1;
        Volatile.Write(ref leaf.Addresses[slot], 0);
        _pages.Set(page, leaf);
        if (IsSparse(leaf))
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
        else if (IsSparse(old))
        {
            // Halving at each quarter, repeated while it holds, in one copy: IDs that fell below a quarter
            // before this step came to the leaf get the leaf the halvings would have left, with room for twice
            // the smallest power of two they fit.
            ReplaceCharged(page, old, Copy(old, old.Taken, 2 * CapacityFor(old.Taken)));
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

    // For the tests of the engine: the root of the pages, which a read takes first.
    internal object? PagesRoot => _pages.Root;

    // Under the lock of the writes, as a text of the ID is published: from now on a read may resolve the ID,
    // so the leaf of its page and every copy made of it wait for the reads when a change lets them go (see
    // the class). Returns the address of the ID, from the leaf it marked.
    public ArenaAddress Reach(uint id)
    {
        var leaf = _pages.Get(id >> 6)!;
        leaf.Reached = true;
        var packed = (ulong)leaf.Addresses[leaf.IndexOf(id)];
        return new ArenaAddress((uint)(packed >> 32), (uint)packed);
    }

    // Puts the new leaf, charged by Copy, in place of the old one. A leaf a read may hold is handed over with
    // the branches the change drops, to be released after the reads; one no read has reached is released at
    // once (see the class). A refusal of the room or of the branches the change needs releases the new leaf
    // and changes nothing.
    private void ReplaceCharged(uint page, Leaf? old, Leaf? current)
    {
        // Room first, so that the hand-over after the change cannot fail: the two arrays of an old leaf a read
        // may hold, and, when the page goes, the most branches one change drops.
        var room = old is { Reached: true } ? LeafArrays : 0;
        if (current is null)
        {
            room += TextPages<Leaf>.MostDroppedByOneChange;
        }

        var reserved = page == 0 ? 1UL : 0;
        try
        {
            if (room != 0)
            {
                _budget.ReserveAfterReads(room);
            }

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

        if (old is { Reached: true })
        {
            _budget.ReleaseAfterReads(old.Addresses);
            _budget.ReleaseAfterReads(old.Ordinals);
        }
        else if (old is not null)
        {
            AssertMapsNoPublishedText(old);
            _budget.Release(LeafArrayBytes(old.Capacity));
        }
    }

    // A leaf no read has reached maps no text whose block is published, so no published root or index entry
    // names one of its IDs (see the class).
    [Conditional("DEBUG")]
    private void AssertMapsNoPublishedText(Leaf leaf)
    {
        for (var taken = leaf.Taken; taken != 0; taken &= taken - 1)
        {
            var packed = (ulong)leaf.Addresses[leaf.IndexOf((uint)BitOperations.TrailingZeroCount(taken))];
            var address = new ArenaAddress((uint)(packed >> 32), (uint)packed);
            Debug.Assert(address.IsNull || _arena.IsPrepared(address), "A leaf no read has reached maps a published text.");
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

    // A leaf for the taken IDs with room for the capacity, its arrays charged before it is made.
    private Leaf Copy(Leaf? old, ulong taken, int capacity)
    {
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
            expanded = new Leaf(allocated, taken, capacity) { Reached = old is { Reached: true } };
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

    // Whether the IDs of the leaf have fallen to a quarter of its room, so that the maintenance trims it (see
    // the class).
    private static bool IsSparse(Leaf leaf) => 4 * BitOperations.PopCount(leaf.Taken) <= leaf.Capacity;

    private static ulong Bit(uint id) => 1UL << (int)(id & 63);

    internal sealed class Leaf(ulong allocated, ulong taken, int capacity)
    {
        public readonly long[] Addresses = new long[capacity];
        public readonly int[] Ordinals = new int[capacity];
        public readonly ulong Allocated = allocated;
        public ulong Taken = taken;

        // Whether a text of the page was published while this leaf or one it was copied from mapped it (Reach).
        public bool Reached;

        public int Capacity => Addresses.Length;

        public int IndexOf(uint id)
        {
            var bit = Bit(id);
            Debug.Assert((Allocated & bit) != 0);
            return BitOperations.PopCount(Allocated & (bit - 1));
        }
    }
}
