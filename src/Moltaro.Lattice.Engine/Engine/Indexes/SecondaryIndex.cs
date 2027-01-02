using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Indexes;

// One declared secondary index of one entity type on one node, kept with the data: its parts from the
// schema, the layout of its entries (IndexLayout), their order (IndexOrder) and its tree (OrderedTree)
// (decision on index access; docs/design/ordered-index.md). The table of an entity type holds one for
// each index its type declares. A single-field index has one part and a composite one several, in the
// order the schema declares; a part may be null, and a null is a value of the index like any other.
//
// The key of a root. Every state of a root contributes one entry to an index over its fields, and one for each different key
// of its members to an index over the members of a collection (SecondaryIndex.Members.cs), made from its stored
// values (IndexLayout.WriteEntry), under the identity of its root entry. An entry is a hint: a search
// reads the root of each entry of its run and returns the entity only if the current state of the root
// has the key it looks for (HasKey). So a reader never finds an entity under a key the entity no longer
// has, and finds every entity that has the key for the whole search.
//
// A write. What a write does to the index is decided once, in the hold that prepares it, once its new
// root is written: the entry the root it replaces contributes against the entry the new root
// contributes, the same bytes being nothing (ChangeOf). Both roots stay as they are until the write is
// published or withdrawn (Writes.WriteCoordinator), and the decision is recorded with the prepared change
// (Entities.PreparedChange), which every later step reads; an entry is built only by the step that
// inserts, removes or rewrites it. What the place where the effects of a write are installed calls, for
// each index the write changes, under the lock of the writes, on a master and on a child alike:
// - in the hold that prepares the changes of one publication: TryReserve, once, for what they all need;
//   false when the arena cannot hold it, which refuses them as changes the memory budget cannot hold, with
//   nothing taken; then, once every index has what they need, the top-up of the standing reserve (TopUp);
// - when the changes are withdrawn before their publication: Release, once;
// - in its publication, before the stores that publish the root and the position: InstallNew;
// - after the position, before the old root or the deleted entry is retired: RemoveOld.
// So the entries of one publication are installed in this order: the new entries, then the root, then
// the old entries go; each by its own stores, and the check of a found entry against its root covers
// the moments between. A child that applies a transaction of several effects installs the new entries
// of every effect before its position and removes the old ones after it.
//
// A unique index lets a value, a key with no null part, belong to one root only (decision on unique
// indexes): a write that sets or moves a value is checked against the published tree before anything is
// reserved for it, by one descent to the first entry of the value (TryFindOwner); the prepared and
// unpublished writes that claim a value are the write coordinator's to know (Entities.ChangePublisher,
// Writes.WriteCoordinator). A key with a null in any part is not compared.
//
// A child that loads and a master that replays its journal keep no index while they do; each index is then
// built once from the live roots, before the node is ready (Build), and kept by every change from then on.
// An entry the stream of a child contradicts, one to add that the index holds or one to take away that it
// does not hold, is a divergence: the publication fails and faults the child (OrderedTree.Insert, Remove).
//
// Memory. The nodes are blocks of the arena, counted in its live, prepared and retired bytes and so in
// the budget of the instance. The close frees them with the arena. An entry of a write is made in
// scratch of the publishing thread that the index holds, of the widest entry, charged to the budget and
// allocated when the database opens, as the separator of a split is in the tree (ReportHeld); the sorted
// entries of a build are charged for the build alone (SortedEntries). Readers take no lock; only the holder
// of the lock of the writes calls the members of a write.
//
// The end of a load. A search the application keeps refers to its index for as long as it is kept, so the index lets go
// of its data once its load has ended (LetGo). What a step reads before the protection of reads refuses it stays: the
// layout and the protection.
internal sealed partial class SecondaryIndex
{
    private readonly RootLayout _roots;

    private Arena _arena;

    private IndexOrder _order;

    // The entry a step of a write inserts, removes or rewrites: the publishing thread's alone.
    private byte[] _entry;

    private SecondaryIndex(LatticeIndex definition, RootLayout roots, Arena arena, ReadEpochs epochs, IndexLayout layout, IndexOrder order, OrderedTree tree)
    {
        Definition = definition;
        Epochs = epochs;
        _roots = roots;
        _arena = arena;
        _order = order;
        _entry = arena.Budget.Allocate<byte>(layout.WidestEntryBytes);
        Layout = layout;
        Tree = tree;
        IsUnique = definition.IsUnique;
        IsOverMembers = layout.Members is not null;
    }

    // The index as the schema declares it.
    public LatticeIndex Definition { get; }

    // Whether the schema declares the index unique.
    public bool IsUnique { get; }

    // How its entries and nodes lie in the arena.
    public IndexLayout Layout { get; }

    // The protection of the reads of its data, through which each round of a search enters.
    public ReadEpochs Epochs { get; }

    // Its tree, which a search descends inside the protection of reads.
    public OrderedTree Tree { get; private set; }

    // The order of its entries, by which a walk tells where it ends (IndexWalk).
    public IndexOrder Order => _order;

    // Adds the two arrays of the widest entry that the budget charges for the index: the entry of a write
    // and the separator of its tree.
    public void ReportHeld(List<HeldArray> held)
    {
        held.Add(new HeldArray(nameof(SecondaryIndex), typeof(byte), _entry.Length));
        Tree.ReportHeld(held);
    }

    // The index of the declaration for the entity type whose roots have the layout given, empty and so
    // without a node, its nodes in the arena given, its replaced nodes retired into the list given; when
    // the database opens. An index the layout refuses fails the open with the LatticeException of
    // IndexLayout.Compile.
    public static SecondaryIndex Open(LatticeIndex definition, RootLayout roots, Arena arena, RetiredMemory retired,
        IndexLayout? prepared = null)
    {
        var layout = prepared ?? IndexLayout.Compile(definition, roots);
        var order = new IndexOrder(layout, arena);

        return new SecondaryIndex(definition, roots, arena, retired.Epochs, layout, order, new OrderedTree(layout, order, arena, retired));
    }

    // Once the load has ended: no read is inside, and nothing writes it any more.
    public void LetGo()
    {
        _arena = null!;
        _order = null!;
        _entry = null!;
        Tree = null!;
    }

    // For a search inside the protection of reads: whether the root, the current state of the entity an
    // entry of the run names, has the key of the search: the order of the index between the two is zero
    // (IndexOrder.HasKey), so that a hint is checked by the order the tree is ordered by. Allocates nothing.
    public bool HasKey(in RootReader root, scoped in SearchKey key) => _order.HasKey(root, key);

    // For a walk inside the protection of reads, whose entries have different keys: whether the root, the
    // current state of the entity an entry of the walk names, still has the key of that entry, by the order
    // of the index, so that a walk returns an entity only at the place of its key and in the order it walks.
    // The entry the root contributes is written on the stack by the writer of entries and compared with the
    // entry as two entries are (IndexLayout.WriteEntry, IndexOrder.SameKey), so the check is the order the
    // tree is ordered by and needs no comparison of its own. Allocates nothing; the scratch is not zeroed,
    // since the entry writes every byte the order reads of it.
    [SkipLocalsInit]
    public bool HasKeyOf(in RootReader root, ReadOnlySpan<byte> entry)
    {
        Span<byte> written = stackalloc byte[Layout.WidestEntryBytes];
        var length = Layout.WriteEntry(root, default, written);

        return _order.SameKey(written[..length], entry);
    }

    // For a condition of a search, inside the protection of reads: whether a search of this index by one of the keys finds the
    // root, its entry lying between the ends of that key. The entry is written under the identity it has: under none it would
    // equal the end before every entry of a key. The entries of the keys lie apart and in their order, so halves find the one.
    // Not for an index over members (HasMemberWithOneOf). Allocates nothing, and the scratch is not zeroed, as in HasKeyOf.
    // Never compiled through the tiers: with their profile a condition by a set of 100 values took 9 to 12 % longer, also when
    // the writing of the entry was kept out of it (a rented ARM64 machine, 16 cores).
    [SkipLocalsInit, MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool HasOneOf(in RootReader root, RootHandle identity, ref IndexKeys keys)
    {
        Span<byte> written = stackalloc byte[Layout.WidestEntryBytes];

        return LiesInOneOf(written[..Layout.WriteEntry(root, identity, written)], ref keys);
    }

    // Whether the entry lies between the ends of one of the keys, by halves (HasOneOf). Inlined, since a condition
    // over fields asks it once for every match of a search.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool LiesInOneOf(ReadOnlySpan<byte> entry, ref IndexKeys keys)
    {
        var (first, last) = (0, keys.Count - 1);

        while (first <= last)
        {
            var middle = first + ((last - first) / 2);
            keys.StandAt(middle);
            var side = IndexWalk.SideOf(this, keys.Key, entry);

            if (side == 0)
            {
                return true;
            }

            if (side < 0)
            {
                last = middle - 1;
            }
            else
            {
                first = middle + 1;
            }
        }

        return false;
    }

    // Under the lock of the writes, in the hold that prepares a replace, once its new root is written: what
    // the replace does to the index, from the root the entity has and the root the write publishes, both the
    // write's own until it is published or withdrawn (see the class). None when they contribute entries of
    // the same bytes (IndexLayout.SameEntry); otherwise Rewrite when their keys are equal by the order, a
    // text under another case or a Decimal of another scale, and Move when they are not (IndexOrder.SameKey).
    // An insert of an entity is an Insert into every index and a delete a Remove. Builds no entry and
    // allocates nothing.
    public IndexChangeEnum ChangeOf(in RootReader replaced, in RootReader root)
    {
        if (Layout.SameEntry(replaced, root))
        {
            return IndexChangeEnum.None;
        }

        return _order.SameKey(replaced, root) ? IndexChangeEnum.Rewrite : IndexChangeEnum.Move;
    }

    // Under the lock of the writes, in the hold that prepares a write that sets or moves a value of this
    // unique index, once its new root is written: the root entry of the published root that holds the value
    // the root given contributes, true; false when no root holds it, and for a key with a null in any part,
    // which is not checked. Between two publications the tree holds one entry for each live root, under the
    // identity of its root entry, and nothing else, so an entry of the value names its owner. One descent, to
    // the first entry at or after the entry of the value under the lowest identity, compared by the order of
    // the index, which is the comparison of every part; where that place is past the end of a leaf, one more
    // descent at the fence, to the first entry of the leaf beside, as a walk goes on (IndexWalk). The fence
    // is a separator, which is not read as an owner: a separator is a copy of an entry, made when its leaf
    // split, that stays in its inner node when that entry leaves its leaf (OrderedTree.Remove changes only
    // the leaf; only the removal of a whole leaf or a merge takes a separator away), so it may be the copy of
    // a removed entry, or of an entry rewritten since. Writes the entry into the scratch of the publishing
    // thread.
    public bool TryFindOwner(in RootReader root, out RootHandle owner)
    {
        owner = default;

        if (Layout.HasNull(root))
        {
            return false;
        }

        var entry = _entry.AsSpan(0, Layout.WriteEntry(root, default, _entry));
        var place = Tree.Seek(entry, SeekSideEnum.AtOrAfter);

        if (!place.HasEntry && place.HasFence)
        {
            place = Tree.Seek(place.Fence, SeekSideEnum.AtOrAfter);
        }

        if (!place.HasEntry || !_order.SameKey(place.Entry, entry))
        {
            return false;
        }

        owner = IndexLayout.IdentityOf(place.Entry);

        return true;
    }

    // Under the lock of the writes: whether two roots, prepared or published, contribute
    // one value of this unique index: keys with no null part, equal by the order of the index.
    public bool IsValueOf(in RootReader root, in RootReader other) =>
        !Layout.HasNull(root) && _order.SameKey(root, other);

    // After the build, under the lock of the writes: whether the tree holds one value of this unique index
    // twice (OrderedTree.HoldsAKeyTwice).
    public bool HoldsAValueTwice() => Tree.HoldsAKeyTwice();

    // Under the lock of the writes, once a node has loaded and before it is ready, on an index no change has
    // kept: builds its tree from the live roots of its entity type in the table given, count of them
    // (OrderedTree.Build). BudgetRefusedException when the budget cannot hold their sorted entries or the arena
    // the nodes. An index of no root, and one over members of which no root has any, stays empty.
    public void Build(RootTable roots, uint typeId, int count)
    {
        var capacity = IsOverMembers ? CountMembers(roots, typeId) : count;

        if (capacity == 0)
        {
            return;
        }

        using var entries = new SortedEntries(_arena.Budget, Layout, capacity);

        foreach (var (handle, root) in LiveRoots(roots, typeId))
        {
            if (IsOverMembers)
            {
                AddMembers(entries, handle, root);
            }
            else
            {
                entries.Add(new RootReader(_arena, _roots, root), handle);
            }
        }

        entries.Sort(_order);

        if (IsOverMembers)
        {
            entries.LeaveOutRepeated(_order);
            Entries = entries.Count;
        }

        Tree.Build(entries);
    }

    private static IEnumerable<(RootHandle Handle, ArenaAddress Root)> LiveRoots(RootTable roots, uint typeId)
    {
        for (var slot = 0u; slot < (uint)roots.SlotExtent; slot++)
        {
            var entry = roots.EntryOfSlot(slot);

            if (entry.State == RootStateEnum.Live && entry.TypeId == typeId)
            {
                yield return (new RootHandle(entry.Generation, slot), entry.Root);
            }
        }
    }

    // Under the lock of the writes, in the hold that prepares changes: reserves what the inserts and the
    // removes the changes of one publication make to the index need, summed over them
    // (OrderedTree.TryReserve, CountsOf). False when the arena cannot hold it, with nothing taken (see the
    // class).
    public bool TryReserve(int inserts, int removes) => Tree.TryReserve(inserts, removes);

    // Under the lock of the writes: gives back what TryReserve took for changes withdrawn before their
    // publication.
    public void Release(int inserts, int removes) => Tree.Release(inserts, removes);

    // Under the lock of the writes, in the hold that prepares a write, once every index of the write has what
    // the write needs: tops the standing reserve of the tree up, as far as the arena gives
    // (OrderedTree.TopUp).
    public void TopUp() => Tree.TopUp();

    // Under the lock of the writes, before a write is refused for memory: gives back what the pool of the
    // tree holds above the lesser bound of the writes prepared and not published
    // (OrderedTree.GiveBackReserve).
    public void GiveBackReserve() => Tree.GiveBackReserve();

    // Under the lock of the writes, in the publication of the write, before the stores of its root: adds the
    // entry the root the write publishes contributes, under the handle of the root entry, for an Insert or a
    // Move, from what was reserved. Allocates nothing; does nothing for another change.
    public void InstallNew(IndexChangeEnum change, RootHandle handle, ArenaAddress root)
    {
        if (change is IndexChangeEnum.Insert or IndexChangeEnum.Move)
        {
            Tree.Insert(EntryOf(handle, root));
        }
    }

    // Under the lock of the writes, in the publication of the write, after its position and before what it
    // replaced or deleted is retired: takes away the entry the replaced root contributes for a Remove or a
    // Move, and for a Rewrite replaces it at its place by the entry of the root the write publishes.
    // Allocates nothing; does nothing for another change.
    public void RemoveOld(IndexChangeEnum change, RootHandle handle, ArenaAddress replaced, ArenaAddress root)
    {
        switch (change)
        {
            case IndexChangeEnum.Remove or IndexChangeEnum.Move:
                Tree.Remove(EntryOf(handle, replaced));
                break;

            case IndexChangeEnum.Rewrite:
                Tree.Rewrite(EntryOf(handle, root));
                break;
        }
    }

    // The inserts and the removes a change of the index takes in its tree: an insert for Insert, Move and
    // Rewrite, a remove for Remove and Move; none for None. Inlined, so that a reservation and a release make
    // no call for it (JIT listing at full optimization).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (int Inserts, int Removes) CountsOf(IndexChangeEnum change) => change switch
    {
        IndexChangeEnum.Insert or IndexChangeEnum.Rewrite => (1, 0),
        IndexChangeEnum.Remove => (0, 1),
        IndexChangeEnum.Move => (1, 1),
        _ => (0, 0),
    };

    // The entry the root contributes under the handle, in the scratch of the publishing thread. Not inlined: the writing of an
    // entry would stand in the publication that every write passes, 1,800 bytes of machine code more, and a replace that changes
    // no key took 2 to 3 % longer so (a rented ARM64 machine, 16 cores).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ReadOnlySpan<byte> EntryOf(RootHandle handle, ArenaAddress root) =>
        _entry.AsSpan(0, Layout.WriteEntry(new RootReader(_arena, _roots, root), handle, _entry));
}
