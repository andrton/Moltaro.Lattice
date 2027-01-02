using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Indexes;

// What an index over the members of a collection does otherwise (docs/design/ordered-index.md, "An index over the members
// of a collection"): a state of an entity gives it one entry for each different key of its members, none for an entity
// without members. Keys equal by the order of the index are one key, whichever member they come from and however they are
// spelled, so a change moves only the keys one of the two states lacks, and no entry is ever rewritten.
internal sealed partial class SecondaryIndex
{
    // For a round of a search (EntityTable.EntriesPerRound): so many members looked at are the work of one more entry passed. A
    // round over entities of fewer members keeps its 256 entries, and no condition looks at more than 16,384 members in a round
    // before the last entity of it: under 5 ms, at 280 ns a member.
    private const int MembersOfAnEntry = 64;

    // Whether the index goes through a collection.
    public bool IsOverMembers { get; }

    // For the build: the most members a root of the build has.
    public int MostMembersBuilt { get; private set; }

    // The entries of the index over members, those reserved for a write included. Settable for the tests of the engine
    // (exception X3, docs/work/exceptions.md).
    internal long Entries { get; set; }

    // For the tests of the engine (exception X3, docs/work/exceptions.md): called when a condition writes its one key, or the
    // ends of it, for the members of an entity.
    internal Action? EndsWritten { get; set; }

    // Under the lock of the writes, in the hold that prepares a replace, once its new root is written: whether the member of
    // each ordinal gives both roots the same key, which is no change. A replace that leaves the collection as it was is known by
    // one member. False for an insert and a delete, which have one root.
    public bool KeepsEveryMember(ArenaAddress replaced, ArenaAddress root)
    {
        if (replaced.IsNull || root.IsNull)
        {
            return false;
        }

        Span<byte> oldScratch = stackalloc byte[MemberReader.ScratchBytes];
        Span<byte> newScratch = stackalloc byte[MemberReader.ScratchBytes];
        var old = ReaderOf(replaced, oldScratch);
        var current = ReaderOf(root, newScratch);

        if (old.Count != current.Count)
        {
            return false;
        }

        // The members of one collection are the same: the keys differ by the fields of the entity, which all of them share.
        var compared = current.HasMembersOf(old) ? Math.Min(1, current.Count) : current.Count;

        for (var ordinal = 0; ordinal < compared; ordinal++)
        {
            old.Ordinal = ordinal;
            current.Ordinal = ordinal;

            if (_order.CompareKeys(old, current) != 0)
            {
                return false;
            }
        }

        return true;
    }

    // Under the lock of the writes, in the hold that prepares a change, once its new root is written: which members bring a
    // key the index does not hold for the entity, and which take one away. The root replaced is null for an insert, the
    // new one for a delete. BudgetRefusedException when the budget cannot hold the change, with nothing taken.
    public MemberChange ChangeOfMembers(ArenaAddress replaced, ArenaAddress root)
    {
        var came = KeysOf(root, out var inserts);
        int[] went;
        int removes;

        try
        {
            went = KeysOf(replaced, out removes);
        }
        catch
        {
            _arena.Budget.Release(came);
            throw;
        }

        if (inserts != 0 && removes != 0)
        {
            LeaveOutKeysOfBoth(root, came, ref inserts, replaced, went, ref removes);
        }

        return new MemberChange(came, inserts, went, removes);
    }

    // The members of a root of the entity type, equal ones too.
    public int MembersOf(ArenaAddress root) => ReaderOf(root, stackalloc byte[MemberReader.ScratchBytes]).Count;

    // For the build: the members of every live root, equal ones too. BudgetRefusedException for more than one sort can hold.
    private int CountMembers(RootTable roots, uint typeId)
    {
        var count = 0L;

        foreach (var (_, root) in LiveRoots(roots, typeId))
        {
            var members = MembersOf(root);

            MostMembersBuilt = Math.Max(MostMembersBuilt, members);
            count += members;
        }

        return count <= Array.MaxLength ? (int)count : throw new BudgetRefusedException(LatticeLimitEnum.Memory);
    }

    // For the build: the entry of every member of the root. Those of equal keys go once the entries are sorted.
    private void AddMembers(SortedEntries entries, RootHandle handle, ArenaAddress root)
    {
        Span<byte> scratch = stackalloc byte[MemberReader.ScratchBytes];
        var reader = ReaderOf(root, scratch);

        for (var ordinal = 0; ordinal < reader.Count; ordinal++)
        {
            reader.Ordinal = ordinal;
            entries.Add(reader, handle);
        }
    }

    // TryReserve for the entries the changes of one publication bring and take away. Entities do not bound the entries of such
    // an index, as they do those of an index over fields, so it refuses more than the array a build sorts can hold. An open
    // needs more places than there are entries, one for each of the equal members too (CountMembers).
    public bool TryReserveEntries(long inserts, long removes)
    {
        if (Entries + inserts > Array.MaxLength || removes > int.MaxValue)
        {
            return false;
        }

        if ((inserts | removes) != 0 && !TryReserve((int)inserts, (int)removes))
        {
            return false;
        }

        Entries += inserts;

        return true;
    }

    // Release of what TryReserveEntries took.
    public void ReleaseEntries(long inserts, long removes)
    {
        if ((inserts | removes) != 0)
        {
            Release((int)inserts, (int)removes);
            Entries -= inserts;
        }
    }

    // In the publication of the change, before the stores of its root: adds the entry of each key that came. Allocates
    // nothing.
    public void InstallNew(in MemberChange change, RootHandle handle, ArenaAddress root)
    {
        if (change.Inserts == 0)
        {
            return;
        }

        Span<byte> scratch = stackalloc byte[MemberReader.ScratchBytes];
        var reader = ReaderOf(root, scratch);

        foreach (var ordinal in change.Came)
        {
            reader.Ordinal = ordinal;
            Tree.Insert(_entry.AsSpan(0, Layout.WriteEntry(reader, handle, _entry)));
        }
    }

    // In the publication of the change, after its position and before the root given, which it replaced or deleted, is
    // retired: takes away the entry of each key that went. Allocates nothing.
    public void RemoveOld(in MemberChange change, RootHandle handle, ArenaAddress replaced)
    {
        if (change.Removes == 0)
        {
            return;
        }

        Span<byte> scratch = stackalloc byte[MemberReader.ScratchBytes];
        var reader = ReaderOf(replaced, scratch);

        foreach (var ordinal in change.Went)
        {
            reader.Ordinal = ordinal;
            Tree.Remove(_entry.AsSpan(0, Layout.WriteEntry(reader, handle, _entry)));
        }

        Entries -= change.Removes;
    }

    // For a walk inside the protection of reads: whether a member gives the root, the current state of the entity an entry
    // of the walk names, the key of that very entry, as HasKeyOf asks of a root. Another key of the entity does not count,
    // also when the search looks for it, so that the entity is returned at the place of a key it has. All its members count to
    // what the round has passed, also when the first has the key.
    [SkipLocalsInit]
    public bool HasMemberWithKeyOf(in RootReader root, ReadOnlySpan<byte> entry, ref int passed)
    {
        Span<byte> scratch = stackalloc byte[MemberReader.ScratchBytes];
        Span<byte> written = stackalloc byte[Layout.WidestEntryBytes];
        var reader = new MemberReader(root, Layout.Members!, scratch);

        passed += reader.Count / MembersOfAnEntry;

        for (var ordinal = 0; ordinal < reader.Count; ordinal++)
        {
            reader.Ordinal = ordinal;

            if (_order.SameKey(written[..Layout.WriteEntry(reader, default, written)], entry))
            {
                return true;
            }
        }

        return false;
    }

    // What HasOneOf is for an index over fields: whether a member gives the root an entry between the ends of one of the keys. A
    // single key, or its ends when it is not a full one, is written once for all members. Of several keys each member finds its
    // own by halves, so that a large set costs its logarithm for a member. All members count to what the round has passed, as
    // in HasMemberWithKeyOf.
    [SkipLocalsInit]
    public bool HasMemberWithOneOf(in RootReader root, RootHandle identity, ref IndexKeys keys, ref int passed)
    {
        Span<byte> scratch = stackalloc byte[MemberReader.ScratchBytes];
        Span<byte> written = stackalloc byte[Layout.WidestEntryBytes];
        var reader = new MemberReader(root, Layout.Members!, scratch);

        passed += reader.Count / MembersOfAnEntry;

        if (keys.Count != 1)
        {
            for (var ordinal = 0; ordinal < reader.Count; ordinal++)
            {
                reader.Ordinal = ordinal;

                if (LiesInOneOf(written[..Layout.WriteEntry(reader, identity, written)], ref keys))
                {
                    return true;
                }
            }

            return false;
        }

        keys.StandAt(0);

        if (IndexWalk.IsFullKey(Layout, keys.Key))
        {
            return HasMemberWithKey(ref reader, keys.Key);
        }

        if (keys.Key.HasPrefix)
        {
            return HasMemberWithBeginning(ref reader, keys.Key);
        }

        Span<byte> ends = stackalloc byte[2 * SearchKey.ScratchBytes];

        EndsWritten?.Invoke();
        var lower = IndexWalk.Lower(Layout, keys.Key, ends[..SearchKey.ScratchBytes]);
        var upper = IndexWalk.Upper(Layout, keys.Key, ends[SearchKey.ScratchBytes..]);

        for (var ordinal = 0; ordinal < reader.Count; ordinal++)
        {
            reader.Ordinal = ordinal;

            var entry = written[..Layout.WriteEntry(reader, identity, written)];

            if (_order.Compare(lower, entry) <= 0 && _order.Compare(upper, entry) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    // The same by one full key, which a member has or has not: it is compared where it lies, and no entry is written for it.
    // Among 1,000 members of which none matches that took 175 ns a member in place of 280 (a rented ARM64 machine, 16 cores).
    [SkipLocalsInit]
    private bool HasMemberWithKey(ref MemberReader reader, in IndexKey bound)
    {
        Span<byte> scratch = stackalloc byte[SearchKey.ScratchBytes];

        EndsWritten?.Invoke();
        var key = new SearchKey(Layout, bound, default, scratch);

        for (var ordinal = 0; ordinal < reader.Count; ordinal++)
        {
            reader.Ordinal = ordinal;

            if (_order.HasKey(reader, key))
            {
                return true;
            }
        }

        return false;
    }

    // The same by the beginning of a text, whose two ends are one text: one comparison with it says whether a member has it.
    [SkipLocalsInit]
    private bool HasMemberWithBeginning(ref MemberReader reader, in IndexKey bound)
    {
        Span<byte> scratch = stackalloc byte[SearchKey.ScratchBytes];
        Span<byte> written = stackalloc byte[Layout.WidestEntryBytes];

        EndsWritten?.Invoke();
        var beginning = IndexWalk.Upper(Layout, bound, scratch);

        for (var ordinal = 0; ordinal < reader.Count; ordinal++)
        {
            reader.Ordinal = ordinal;

            if (_order.HasParts(beginning, written[..Layout.WriteEntry(reader, default, written)]))
            {
                return true;
            }
        }

        return false;
    }

    // The ordinals of the members of the root, one for each different key, in the order of the index, at the start of an array
    // charged to the budget; of equal members the first. None for no root.
    private int[] KeysOf(ArenaAddress root, out int count)
    {
        count = 0;

        if (root.IsNull)
        {
            return [];
        }

        Span<byte> leftScratch = stackalloc byte[MemberReader.ScratchBytes];
        Span<byte> rightScratch = stackalloc byte[MemberReader.ScratchBytes];
        var left = ReaderOf(root, leftScratch);
        var right = ReaderOf(root, rightScratch);
        var ordinals = _arena.Budget.Allocate<int>(left.Count);

        for (var ordinal = 0; ordinal < ordinals.Length; ordinal++)
        {
            ordinals[ordinal] = ordinal;
        }

        try
        {
            // It allocates, for the comparer, and so can fail for memory.
            ordinals.AsSpan().Sort(new ByKey(this, root));
        }
        catch
        {
            _arena.Budget.Release(ordinals);
            throw;
        }

        foreach (var ordinal in ordinals)
        {
            if (count > 0)
            {
                left.Ordinal = ordinals[count - 1];
                right.Ordinal = ordinal;

                if (_order.CompareKeys(left, right) == 0)
                {
                    continue;
                }
            }

            ordinals[count++] = ordinal;
        }

        return ordinals;
    }

    // Takes the keys both roots have out of both lists, which are in the order of the index: the index holds their entries
    // already, and the tree refuses a second one.
    private void LeaveOutKeysOfBoth(ArenaAddress root, Span<int> came, ref int inserts, ArenaAddress replaced, Span<int> went, ref int removes)
    {
        Span<byte> newScratch = stackalloc byte[MemberReader.ScratchBytes];
        Span<byte> oldScratch = stackalloc byte[MemberReader.ScratchBytes];
        var current = ReaderOf(root, newScratch);
        var old = ReaderOf(replaced, oldScratch);
        var (nextCame, nextWent, keptCame, keptWent) = (0, 0, 0, 0);

        while (nextCame < inserts || nextWent < removes)
        {
            int order;

            if (nextCame < inserts && nextWent < removes)
            {
                current.Ordinal = came[nextCame];
                old.Ordinal = went[nextWent];
                order = _order.CompareKeys(current, old);
            }
            else
            {
                order = nextCame < inserts ? -1 : 1;
            }

            if (order < 0)
            {
                came[keptCame++] = came[nextCame++];
            }
            else if (order > 0)
            {
                went[keptWent++] = went[nextWent++];
            }
            else
            {
                nextCame++;
                nextWent++;
            }
        }

        inserts = keptCame;
        removes = keptWent;
    }

    // The members of a root of the entity type, for the keys they give this index.
    private MemberReader ReaderOf(ArenaAddress root, Span<byte> scratch) =>
        new(new RootReader(_arena, _roots, root), Layout.Members!, scratch);

    // The order of two members of one root by the keys they give the index, of equal keys by their ordinals.
    private readonly struct ByKey(SecondaryIndex index, ArenaAddress root) : IComparer<int>
    {
        public int Compare(int left, int right)
        {
            Span<byte> leftScratch = stackalloc byte[MemberReader.ScratchBytes];
            Span<byte> rightScratch = stackalloc byte[MemberReader.ScratchBytes];
            var leftReader = index.ReaderOf(root, leftScratch);
            var rightReader = index.ReaderOf(root, rightScratch);

            leftReader.Ordinal = left;
            rightReader.Ordinal = right;

            var order = index._order.CompareKeys(leftReader, rightReader);

            return order != 0 ? order : left.CompareTo(right);
        }
    }
}
