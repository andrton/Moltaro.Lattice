using System.Numerics;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Storage.Text;

// Page zero can be held directly. A larger index adds only the radix
// height it needs, published as part of the branch reference. The
// publishing thread changes branches under Writes. Readers acquire each
// published child.
// The array of each branch is charged as docs/design/storage-and-maintenance.md,
// "The memory budget", says: _branches times BranchBytes. A branch a change
// drops gives its charge back at once when only the thread that holds the lock
// of the writes walks the pages, as for the bucket sets and the writer entries.
// When reads walk them outside the lock too (walkedByReads, the pages of the
// locator), the dropped branch keeps its charge until the reads that could hold
// it have left (MemoryBudget.ReleaseAfterReads): a branch the root collapses past
// keeps its first child, so that a read walking the old root still finds its
// page, and such a read reaches every branch the collapse dropped, one for each
// level.
internal sealed class TextPages<T>(MemoryBudget budget, bool walkedByReads) where T : class
{
    private const int Stride = 32;
    private const int Top = 20;
    private static readonly long BranchBytes = MemoryBudget.ArrayBytes<object?>(Stride);
    private readonly MemoryBudget _budget = budget;
    private readonly bool _walkedByReads = walkedByReads;
    private object? _root;
    private int _branches;
    private bool _directFull;

    // The levels of branches, one for each shift from Top down to 0 by the 5 bits a branch takes of an index.
    private const int Levels = Top / 5 + 1;

    // The most branches one change can drop: those its page empties on its path, and those the root
    // collapses past, each at most one for each level. For pages walked by reads, the caller makes room for
    // that many arrays released after the reads before it sets a page to null.
    public const int MostDroppedByOneChange = 2 * Levels;

    public T? Get(uint index)
    {
        var root = Volatile.Read(ref _root);
        if (root is not Branch branch)
        {
            return index == 0 ? (T?)root : null;
        }

        if (index >> (branch.Shift + 5) != 0)
        {
            return null;
        }

        for (var shift = (int)branch.Shift; shift > 0; shift -= 5)
        {
            if (Volatile.Read(ref branch.Children[(index >> shift) & 31]) is not Branch child)
            {
                return null;
            }

            branch = child;
        }

        return (T?)Volatile.Read(ref branch.Children[index & 31]);
    }

    // For the tests of the engine: the root, a page held directly or a branch, which a read takes first.
    internal object? Root => _root;

    // The budget charges the branches as _branches times BranchBytes, and the two move together: the change
    // reserves the bytes of the branches it adds before it makes any, and counts them once they are in place;
    // each branch it drops leaves the count in Drop, which gives its charge back at once, or, for pages walked
    // by reads, hands its array over with the charge to be released after the reads. A refusal by the budget
    // changes nothing. Only a change that sets a page to null drops a branch, and only a change that sets one
    // adds a branch, so a change does one or the other.
    public void Set(uint index, T? page, bool full = false)
    {
        var original = _root;
        if (original is not Branch && index == 0)
        {
            _directFull = full;
            Volatile.Write(ref _root, page);
            return;
        }

        var height = BitOperations.Log2(index) / 5 * 5;
        if (page is null && (original is not Branch top || height > top.Shift))
        {
            return;
        }

        var before = _branches;
        var added = page is null ? 0 : BranchesAdded(original, index, height);
        if (added != 0)
        {
            _budget.Reserve(added * BranchBytes);
        }

        try
        {
            SetBranches(original, index, height, page, full);
        }
        catch
        {
            _budget.Release(added * BranchBytes);
            _branches = before;
            throw;
        }
    }

    // A branch the change dropped. Pages that reads walk hand its array over to be released after the reads,
    // into the room the caller made; other pages release it at once.
    private void Drop(Branch branch)
    {
        _branches--;
        if (_walkedByReads)
        {
            _budget.ReleaseAfterReads(branch.Children);
        }
        else
        {
            _budget.Release(BranchBytes);
        }
    }

    // The branches a page at the index adds: the wraps that raise the root to the height of the
    // index, and the branches below the first absent child on its path.
    private static int BranchesAdded(object? original, uint index, int height)
    {
        if (original is not Branch branch)
        {
            // An empty root adds a path from the height down; a page held directly is wrapped up to
            // the height first, and the index, beyond page zero, leaves that wrapped path below the top.
            return original is null ? height / 5 + 1 : 2 * (height / 5) + 1;
        }

        if (branch.Shift < height)
        {
            return (height - branch.Shift) / 5 + height / 5;
        }

        for (var shift = (int)branch.Shift; shift > 0; shift -= 5)
        {
            if (branch.Children[(index >> shift) & 31] is not Branch child)
            {
                return shift / 5;
            }

            branch = child;
        }

        return 0;
    }

    // Adds the array of each branch to held, when it is given, and returns the bytes the budget charges for them.
    public long ReportHeld(List<HeldArray>? held)
    {
        var bytes = 0L;
        for (var branch = 0; branch < _branches; branch++)
        {
            bytes += HeldArray.Report<object>(held, nameof(TextTable), Stride);
        }

        return bytes;
    }

    // Releases every branch, when the whole structure is let go of: a bucket set after a migration, whose
    // pages only the publishing thread walks.
    public void ReleaseAll()
    {
        _budget.Release(_branches * BranchBytes);
        _branches = 0;
        _root = null;
        _directFull = false;
    }

    private void SetBranches(object? original, uint index, int height, T? page, bool full)
    {
        var root = original as Branch;
        var wraps = 0;
        if (root is null && original is T direct)
        {
            root = new Branch(0) { Count = 1, Full = _directFull ? 1u : 0 };
            root.Children[0] = direct;
            wraps++;
        }

        while (root is not null && root.Shift < height)
        {
            var outer = new Branch(root.Shift + 5) { Count = 1, Full = root.Full == uint.MaxValue ? 1u : 0 };
            outer.Children[0] = root;
            root = outer;
            wraps++;
        }

        root = Set(root, root?.Shift ?? height, index, page, full);
        _branches += wraps;

        while (root is { Count: 1 } && root.Children[0] is { } first)
        {
            Drop(root);
            if (root.Shift == 0)
            {
                _directFull = (root.Full & 1) != 0;
                Volatile.Write(ref _root, first);
                return;
            }

            root = (Branch)first;
        }

        if (root is null)
        {
            _directFull = false;
        }

        Volatile.Write(ref _root, root);
    }

    public uint FirstNonFull()
    {
        if (_root is not Branch first)
        {
            return _directFull ? 1u : 0;
        }

        Branch? branch = first;

        if (branch.Full == uint.MaxValue)
        {
            return 1u << (branch.Shift + 5);
        }

        uint index = 0;
        for (var shift = (int)branch.Shift; shift >= 0 && branch is not null; shift -= 5)
        {
            var slot = BitOperations.TrailingZeroCount(~branch.Full);
            index |= (uint)slot << shift;
            if (shift != 0)
            {
                branch = (Branch?)branch.Children[slot];
            }
        }

        return index;
    }

    public bool IsFull => _root is Branch { Shift: Top, Full: uint.MaxValue };

    public bool TryNext(uint index, out uint number, out T page)
    {
        if (_root is Branch root)
        {
            return Next(root, root.Shift, 0, index, out number, out page);
        }

        number = 0;
        page = (index == 0 ? (T?)_root : null)!;
        return page is not null;
    }

    private Branch? Set(Branch? branch, int shift, uint index, T? page, bool full)
    {
        if (branch is null && page is null)
        {
            return null;
        }

        var created = branch is null;
        branch ??= new Branch(shift);
        var slot = (int)((index >> shift) & 31);
        var previous = branch.Children[slot];
        object? child;
        if (shift == 0)
        {
            child = page;
        }
        else
        {
            var nested = Set((Branch?)previous, shift - 5, index, page, full);
            full = nested?.Full == uint.MaxValue;
            child = nested;
        }

        if ((previous is null) != (child is null))
        {
            branch.Count = (byte)(branch.Count + (child is null ? -1 : 1));
        }

        Volatile.Write(ref branch.Children[slot], child);
        var mask = 1u << slot;
        branch.Full = full ? branch.Full | mask : branch.Full & ~mask;
        if (branch.Count == 0)
        {
            Drop(branch);
            return null;
        }

        if (created)
        {
            _branches++;
        }

        return branch;
    }

    private static bool Next(Branch? branch, int shift, uint prefix, uint index, out uint number, out T page)
    {
        if (branch is not null)
        {
            var first = index > prefix ? (index - prefix) >> shift : 0;
            for (var slot = first; slot < Stride; slot++)
            {
                var start = prefix | (slot << shift);
                if (shift == 0)
                {
                    if (branch.Children[slot] is T found)
                    {
                        number = start;
                        page = found;
                        return true;
                    }
                }
                else if (Next((Branch?)branch.Children[slot], shift - 5, start, index, out number, out page))
                {
                    return true;
                }
            }
        }

        number = 0;
        page = null!;
        return false;
    }

    internal sealed class Branch(int shift)
    {
        public readonly object?[] Children = new object?[Stride];
        public uint Full;
        public readonly byte Shift = (byte)shift;
        public byte Count;
    }
}
