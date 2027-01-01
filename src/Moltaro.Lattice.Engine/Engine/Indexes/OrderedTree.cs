using System.Diagnostics;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Indexes;

// The ordered tree of one secondary index: a B+tree of nodes of the arena whose published nodes never
// change (docs/decisions/index-structures.md, "Secondary index"). Modelled on, not adapted from,
// LMDB, the principle of ROWEX and the walk of LeanStore; docs/design/ordered-index.md names them with
// their licences and commits and tells how a descent, a split, a merge and a growth go. No code is ported.
//
// What it guarantees. A read inside the protection of reads takes no lock, checks no version, never
// retries and never reads freed memory: it loads the root and every child address with acquire semantics,
// and a node a write replaced is retired, not freed, until the reads that could reach it have left
// (Protection.RetiredMemory; ordered-index.md, "How a reader descends, and why it is safe"). A write
// copies each node it changes into a node reserved before its commit, writes the copy whole (NodeWriter),
// publishes it by one store of its address with release semantics and retires what it replaced after that
// store. A node holds one reference for each shared key among its entries and separators while it is
// allocated (Storage.Ordered.NodeStorage; ordered-index.md, "Text references"). A leaf records its last
// insert and its run (Storage.Ordered.NodeHeader), from which an insert that continues a run splits a full
// leaf that is not the last at the insert point, so that the part the run leaves behind stays full; every
// other change clears the record, and the last leaf keeps the rule of an append (ordered-index.md,
// "Writes"). Nothing grows inside a publication: the nodes and the places a publication takes were reserved
// before it, in the pool of the index (NodePool), which also keeps the standing reserve and is never the
// reason of a refusal (ordered-index.md, "The reservation", "The standing reserve"). The tree tells the pool
// of every node it publishes and every node it replaces, from which the pool bounds what the changes
// waiting can take.
//
// What it holds: the address of its root, a leaf or an inner node, null for an empty tree, which the
// publishing thread stores with release semantics and a reader loads with acquire semantics; its height;
// the pool of reserved nodes; the path of the last descent of the publishing thread. Seek runs from reads,
// inside the protection; everything else from the publishing thread, under the lock of the writes, which is
// safe because only the holder of that lock changes, retires or frees what the tree holds, and all but the
// root is its alone.
internal sealed partial class OrderedTree
{
    private readonly IndexLayout _layout;

    private readonly IndexOrder _order;

    private readonly Arena _arena;

    private readonly RetiredMemory _retired;

    // The nodes reserved for the publications of the changes prepared and not published, and the standing
    // reserve, with the places in the retired list for what they retire.
    private readonly NodePool _pool;

    // The address of the root as its number, 0 for an empty tree (see the class), and the height. Every
    // store to either is made inside Insert, Remove or Rewrite, each of which ends in AfterPublication,
    // or inside Build, which ends in NodePool.AfterBuild; both keep the height and the room of the root the
    // pool holds current (NodePool).
    private ulong _root;

    // For the tests of the engine: the packed root of the tree.
    internal ulong Root => _root;

    private int _height;

    // The path of the descent of the publishing thread: the node of each level, from the root at 0, and the
    // child it took in each inner node. Grown before a publication, when a reservation lets the tree grow
    // beyond it.
    private ArenaAddress[] _path = [];

    private int[] _slots = [];

    // Whether the last descent of the publishing thread took the last child of every inner node, so that its
    // leaf is the last of its level: recorded by the descent, which reads those nodes anyway, for every
    // insert.
    private bool _rightmost;

    // The separator a split at the insert point writes when it is not the first entry of the right part as
    // it is (SeparatorOf), of the widest entry's bytes; made once and charged to the budget when the index
    // opens, so that a split allocates nothing.
    private readonly byte[] _separator;

    // The nodes one publication replaced, retired after its store.
    private ArenaAddress[] _replaced = [];

    private int _replacedCount;

    // An empty tree of the layout, whose nodes come from the arena and whose replaced nodes go to the
    // retired list given. It holds no node, and nothing is reserved.
    public OrderedTree(IndexLayout layout, IndexOrder order, Arena arena, RetiredMemory retired)
    {
        _layout = layout;
        _order = order;
        _arena = arena;
        _retired = retired;
        _pool = new NodePool(layout, arena, retired);
        _separator = arena.Budget.Allocate<byte>(layout.WidestEntryBytes);
    }

    // Adds the array of the separator, which the budget charges.
    public void ReportHeld(List<HeldArray> held) => held.Add(new HeldArray(nameof(OrderedTree), typeof(byte), _separator.Length));

    // How many nodes the pool of the tree holds reserved, prepared blocks no reader reaches (NodePool.Count).
    public int ReservedNodes => _pool.Count;

    // The levels of the tree: 0 when it is empty, 1 when its root is a leaf. The pool computes the bounds
    // of a reservation from it (NodePool); the tests of the engine hold that it is the height the nodes of
    // the tree have.
    public int Height => _height;

    // The bytes an entry takes in a leaf besides its own: its offset, in an index with a String part.
    private int OffsetBytes => _layout.HasText ? IndexLayout.OffsetBytes : 0;

    // The bytes a leaf holds for its entries and their offsets.
    private int LeafCapacity => _layout.PayloadBytes - NodeHeader.Size;

    // For a read inside the protection of reads: the one descent of a reader, in either direction, from the
    // root to the leaf whose range holds the probe, with the place of the first entry at or after the probe
    // or of the last entry before it, as the side says, and the fence of that leaf on that side, the nearest
    // separator beside the path on it, which lies in a node that stays allocated while the read is inside
    // (TreePlace; ordered-index.md, "Fences"). It descends once: a place beyond the leaf, after its last
    // entry or before its first, is the walk's to follow at the fence on that side. For the last entry
    // before the probe the descent takes, at each inner node, the child left of a separator equal to the
    // probe, since every entry at or after that separator lies at or after the probe. Default for a tree
    // that holds no entry.
    public TreePlace Seek(scoped in SearchKey probe, SeekSideEnum side)
    {
        var address = LoadRoot();

        if (address.IsNull)
        {
            return default;
        }

        var before = side == SeekSideEnum.Before;
        ReadOnlySpan<byte> fence = default;
        var hasFence = false;
        var node = NodeAt(address);

        while (!node.IsLeaf)
        {
            var child = EntriesBelow(node, probe, equalBelow: !before);

            // The fence on the side of the descent: the separator left of the child for a descent before
            // the probe, right of it for one at or after it.
            if (before && child > 0)
            {
                fence = node.EntryAt(child - 1);
                hasFence = true;
            }
            else if (!before && child < node.Count)
            {
                fence = node.EntryAt(child);
                hasFence = true;
            }

            node = NodeAt(node.ChildAt(child));
        }

        var place = EntriesBelow(node, probe, equalBelow: false) - (before ? 1 : 0);

        return new TreePlace(node, place, fence, hasFence);
    }

    // The same descent by a whole entry, its identity included: a fence of a leaf, at which a walk goes on
    // to the leaf beside, or the entry a walk stands after, in detached form (IndexLayout.Detach). Written
    // a second time, for the kind of its probe, as the binary search of a node is (EntriesBelow).
    public TreePlace Seek(ReadOnlySpan<byte> entry, SeekSideEnum side, ReadOnlySpan<byte[]> segments = default)
    {
        var address = LoadRoot();

        if (address.IsNull)
        {
            return default;
        }

        var before = side == SeekSideEnum.Before;
        ReadOnlySpan<byte> fence = default;
        var hasFence = false;
        var node = NodeAt(address);

        while (!node.IsLeaf)
        {
            var child = EntriesBelow(node, entry, equalBelow: !before, segments);

            // The fence on the side of the descent: the separator left of the child for a descent before
            // the probe, right of it for one at or after it.
            if (before && child > 0)
            {
                fence = node.EntryAt(child - 1);
                hasFence = true;
            }
            else if (!before && child < node.Count)
            {
                fence = node.EntryAt(child);
                hasFence = true;
            }

            node = NodeAt(node.ChildAt(child));
        }

        var place = EntriesBelow(node, entry, equalBelow: false, segments) - (before ? 1 : 0);

        return new TreePlace(node, place, fence, hasFence);
    }

    // Under the lock of the writes, in the hold that prepares changes: reserves the nodes and the places in
    // the retired list that the inserts and the removes given can take, beside those prepared before and not
    // published (NodePool.TryReserve); the standing reserve is TopUp's. True when the reservation is made;
    // false when the arena cannot hold the nodes, or the pool cannot count them, with nothing taken. The path
    // of the descent is grown for the levels the changes waiting can add only once the arena has given the
    // nodes, so that a reservation the arena refuses leaves no managed room behind. An OutOfMemoryException
    // of the native allocator or of the managed heap leaves nothing taken either.
    public bool TryReserve(int inserts, int removes)
    {
        if (!_pool.TryReserve(inserts, removes))
        {
            return false;
        }

        var levels = NodePool.MostLevels(_height, _pool.Inserts);

        if (_path.Length < levels)
        {
            try
            {
                GrowPath(levels);
            }
            catch
            {
                _pool.Release(inserts, removes);
                throw;
            }
        }

        return true;
    }

    // Under the lock of the writes, in the hold that prepares changes, once every index of them has what they
    // need (TryReserve): tops the pool up to the standing reserve, as far as the arena gives
    // (NodePool.TopUp).
    public void TopUp() => _pool.TopUp();

    // Under the lock of the writes: gives back what TryReserve took for changes withdrawn before their
    // publication, the standing reserve with it (NodePool.Release).
    public void Release(int inserts, int removes) => _pool.Release(inserts, removes);

    // Under the lock of the writes, before a write is refused for memory: gives back to the arena every node
    // of the pool above the bound of the changes prepared and not published, the standing reserve with them
    // (NodePool.GiveBackReserve).
    public void GiveBackReserve() => _pool.GiveBackReserve();

    // Under the lock of the writes, in a publication: adds the entry, which the tree does not hold, by copies
    // of the nodes it changes from the reservation, each published by one store, and retires what they
    // replace; the text entries its shared keys reference are published before the first store. Allocates
    // nothing. An entry the tree holds already, by its key and identity, is InvalidOperationException before
    // any store: on a master a defect, on a child the stream contradicting its index, which faults it.
    public void Insert(ReadOnlySpan<byte> entry)
    {
        if (_root == 0)
        {
            _pool.TakeInsert();
            PublishTexts(entry);

            var leaf = TakeNode(out var payload);
            var writer = new NodeWriter(_layout, payload, 0, 1);

            writer.Add(entry);
            Complete(ref writer, leaf, lastInsert: 0, runLength: 0);
            StoreRoot(leaf);
            _height = 1;
        }
        else
        {
            var level = Descend(entry);
            var leafAddress = _path[level];
            var leaf = NodeAt(leafAddress);
            var place = FirstAtOrAfter(leaf, entry);

            if (place < leaf.Count && _order.Compare(entry, leaf.EntryAt(place)) == 0)
            {
                throw new InvalidOperationException($"The index {_layout.Index.Name} holds the entry it is to add already: the entity of the identity {IndexLayout.IdentityOf(entry)} has it under this key.");
            }

            _pool.TakeInsert();
            PublishTexts(entry);

            var edited = new EditedLeaf(leaf, place, entry, EditedLeaf.Inserts);

            // An entry after the last of the last leaf, which does not fit it, leaves the full leaf as it
            // is and starts a new one, so that ascending keys leave full leaves, as LMDB biases its split.
            // Every leaf an insert into the last leaf writes keeps no record: the last leaf keeps this rule.
            if (_rightmost && !Fits(edited) && place == leaf.Count)
            {
                var alone = TakeNode(out var payload);
                var writer = new NodeWriter(_layout, payload, 0, 1);

                writer.Add(entry);
                Complete(ref writer, alone, lastInsert: 0, runLength: 0);
                InsertIntoParent(level - 1, leafAddress, alone, entry);
            }
            else
            {
                PlaceLeaf(level, leafAddress, edited, recordsInsert: !_rightmost);
            }
        }

        AfterPublication();
    }

    // Under the lock of the writes, in a publication: takes the entry away, as Insert adds one. An entry the
    // tree does not hold is InvalidOperationException before any store, as for Insert.
    public void Remove(ReadOnlySpan<byte> entry)
    {
        var level = FindHeld(entry, out var place);

        _pool.TakeRemove();

        var leafAddress = _path[level];
        var leaf = NodeAt(leafAddress);

        if (leaf.Count == 1)
        {
            // A leaf left empty goes away from its parent; a tree left without entries has no node.
            Replaced(leafAddress, leaf);

            if (level == 0)
            {
                StoreRoot(default);
                _height = 0;
            }
            else
            {
                RemoveChild(level - 1);
            }
        }
        else
        {
            var edited = new EditedLeaf(leaf, place, default, EditedLeaf.Removes);

            if (level == 0 || BytesOf(edited) >= LeafCapacity / 4 || !TryMergeLeaf(level, leafAddress, edited))
            {
                PlaceLeaf(level, leafAddress, edited, recordsInsert: false);
            }
        }

        AfterPublication();
    }

    // Under the lock of the writes, in a publication: replaces the entry the tree holds at the place of this
    // one, the same key by the order and the same identity in other bytes, by a copy of its leaf, or a split
    // in the middle when the new bytes do not fit, never at the insert point; reserved as an insert. An entry
    // with no equal is InvalidOperationException before any store, as for Remove.
    public void Rewrite(ReadOnlySpan<byte> entry)
    {
        var level = FindHeld(entry, out var place);

        _pool.TakeInsert();
        PublishTexts(entry);
        PlaceLeaf(level, _path[level], new EditedLeaf(NodeAt(_path[level]), place, entry, EditedLeaf.Replaces), recordsInsert: false);
        AfterPublication();
    }

    // After a build, under the lock of the writes: whether two entries next to each other in the order of the
    // tree have keys equal by the order, neither with a null part, which a unique index may not hold. Entries
    // of one key lie next to each other in that order, whatever lies between other keys, so one walk of every
    // leaf in order, each entry compared with the last one before it that has no null part, finds every value
    // held twice; no descent for an entry, and nothing is allocated.
    public bool HoldsAKeyTwice()
    {
        if (_root == 0)
        {
            return false;
        }

        ReadOnlySpan<byte> previous = default;

        return HoldsAKeyTwice(LoadRoot(), ref previous);
    }

    // The walk of HoldsAKeyTwice below the node, with the last entry with no null part met before it.
    private bool HoldsAKeyTwice(ArenaAddress address, scoped ref ReadOnlySpan<byte> previous)
    {
        var node = NodeAt(address);

        if (!node.IsLeaf)
        {
            for (var child = 0; child <= node.Count; child++)
            {
                if (HoldsAKeyTwice(node.ChildAt(child), ref previous))
                {
                    return true;
                }
            }

            return false;
        }

        for (var place = 0; place < node.Count; place++)
        {
            var entry = node.EntryAt(place);

            if (_layout.HasNull(entry))
            {
                continue;
            }

            if (!previous.IsEmpty && _order.SameKey(previous, entry))
            {
                return true;
            }

            previous = entry;
        }

        return false;
    }

    // For the tests of the engine: the bounds by levels the pool counts for the inserts and the removes given
    // from the tree as it is, the nodes they take and the places they use (NodePool.Bounds).
    public (long Nodes, long Places) BoundsOf(int inserts, int removes)
    {
        var (nodes, places, _) = _pool.BoundsAt(inserts, removes);

        return (nodes, places);
    }

    // Under the lock of the writes: the most levels the tree has once what waits is published (NodePool).
    public int MostLevelsOnceWritten => _pool.MostLevelsOnceWritten;

    // For the tests of the engine: the credits of a leaf and of an inner node of the index (NodePool).
    public (int Leaf, int Inner) Credits => (_pool.LeafCredit, _pool.InnerCredit);

    // For the tests of the engine (exception X3, docs/work/exceptions.md): the next growth of the arrays of
    // the levels of the pool fails in place of its last allocation (NodePool.ArmLevelsFault).
    public void ArmLevelsFault() => _pool.ArmLevelsFault();

    // For the tests of the engine (EngineDatabase.IndexNodes): every live node, in the order of a walk
    // from the root, a node before its children and the children of an inner node in their order, with
    // its level, a copy of each of its entries or separators, and the run length of its record, 0 for an
    // inner node (IndexNode.RunLength). Under the lock of the writes.
    public List<(int Level, List<byte[]> Items, int RunLength)> Nodes()
    {
        var nodes = new List<(int Level, List<byte[]> Items, int RunLength)>();

        if (_root != 0)
        {
            Walk(LoadRoot(), nodes);
        }

        return nodes;
    }

    private void Walk(ArenaAddress address, List<(int Level, List<byte[]> Items, int RunLength)> nodes)
    {
        var node = NodeAt(address);
        var items = new List<byte[]>(node.Count);

        for (var place = 0; place < node.Count; place++)
        {
            items.Add(node.EntryAt(place).ToArray());
        }

        nodes.Add((node.Level, items, node.RunLength));

        if (!node.IsLeaf)
        {
            for (var child = 0; child <= node.Count; child++)
            {
                Walk(node.ChildAt(child), nodes);
            }
        }
    }

    // Room in the path of the descent for the most levels the tree can have while the writes reserved wait,
    // and for the nodes one publication replaces, at most one more than the levels: a remove that merges two
    // leaves replaces both and their parent. Every array is allocated before any is assigned, so that an
    // OutOfMemoryException leaves them as they were, of one length, and a later reservation grows them all.
    // Called only when the path is shorter than the levels given (TryReserve).
    private void GrowPath(int levels)
    {
        var path = new ArenaAddress[levels];
        var slots = new int[levels];
        var replaced = new ArenaAddress[levels + 1];

        _path = path;
        _slots = slots;
        _replaced = replaced;
    }

    // The inserts the root takes before it can split: a node with fewer than LeastSeparators separators,
    // or entries, fits one more. 0 for an empty tree, whose first insert makes a root.
    private int Room() => _root == 0 ? 0 : Math.Max(0, _layout.LeastSeparators - NodeAt(LoadRoot()).Count);

    // The end of a publication: the nodes its store replaced are retired, into the places the pool held for
    // them, and the pool gives back what is above what the changes still waiting and the standing reserve
    // need (NodePool.AfterPublication).
    private void AfterPublication()
    {
        for (var index = 0; index < _replacedCount; index++)
        {
            _retired.RetireNode(_layout, _replaced[index]);
        }

        _pool.AfterPublication(_replacedCount, _height, Room());
        _replacedCount = 0;
    }

    // The leaf of the entry, which the tree holds by its key and its identity, with its place in it;
    // InvalidOperationException before any store when it holds no such entry.
    private int FindHeld(ReadOnlySpan<byte> entry, out int place)
    {
        if (_root != 0)
        {
            var level = Descend(entry);
            var leaf = NodeAt(_path[level]);

            place = FirstAtOrAfter(leaf, entry);

            if (place < leaf.Count && _order.Compare(entry, leaf.EntryAt(place)) == 0)
            {
                return level;
            }
        }

        throw new InvalidOperationException($"The index {_layout.Index.Name} does not hold the entry it is to change: the entity of the identity {IndexLayout.IdentityOf(entry)} has no entry under this key.");
    }

    // The descent of the publishing thread to the leaf of the entry, which records the path and whether the
    // leaf is the last of its level: returns the level of the leaf, the height less one. Only the publishing
    // thread changes the tree, so it reads it without the protection.
    private int Descend(ReadOnlySpan<byte> entry)
    {
        var address = LoadRoot();
        var rightmost = true;

        for (var level = 0; ; level++)
        {
            _path[level] = address;

            var node = NodeAt(address);

            if (node.IsLeaf)
            {
                _rightmost = rightmost;

                return level;
            }

            var slot = ChildOf(node, entry);

            rightmost &= slot == node.Count;
            _slots[level] = slot;
            address = node.ChildAt(slot);
        }
    }

    // The separator of a split at the insert point, between a part that ends with the entry last and a part
    // that starts with the entry first: first itself when the two have one key, otherwise first under the
    // edge identity below every one, written into _separator. Such a split ends a leaf where the run of one
    // key meets the entries of the next, the place a search from the start of that key descends to: it
    // compares equal to this separator and descends right of it, onto the first entry of the key, in one
    // descent, where the first entry of the right part would send it into the leaf before, after its last
    // entry, and again from the root at its fence. Every entry of the left part stays below the separator,
    // since its key is lower, and every entry of the right part at or after it. As PostgreSQL truncates the
    // heap TID of a pivot made between two keys to minus infinity (ordered-index.md, "Writes"). A split in
    // the middle and an append keep the first entry of the second leaf as their separator.
    private ReadOnlySpan<byte> SeparatorOf(ReadOnlySpan<byte> last, ReadOnlySpan<byte> first)
    {
        if (_order.SameKey(last, first))
        {
            return first;
        }

        var separator = _separator.AsSpan(0, first.Length);

        first.CopyTo(separator);
        IndexLayout.WriteIdentity(separator, default);

        return separator;
    }

    // The leaf of the level, changed: published by a copy when it fits a node, otherwise split into two
    // leaves, the first entry of the second the separator between them, or for a split at the insert point
    // the separator SeparatorOf makes (ordered-index.md, "Writes"). For an
    // insert into a leaf that is not the last, recordsInsert: the copy records the insert as its last, and a
    // run one longer when the insert continues the run of the leaf, at the place right after its last insert,
    // up to the threshold of a run; a leaf at that threshold that a continuation does not fit splits at the
    // insert point (RunSplitOf), any other in the middle of its bytes (SplitOf), and the part that holds the
    // new entry records it as its last insert, with no run. Every other leaf written keeps no record: those
    // of a remove, a rewrite, and an insert into the last leaf.
    private void PlaceLeaf(int level, ArenaAddress leafAddress, scoped in EditedLeaf edited, bool recordsInsert)
    {
        var leaf = edited.Leaf;
        var place = edited.Place;
        var continues = recordsInsert && leaf.LastInsert != 0 && place == leaf.LastInsert;

        Replaced(leafAddress, leaf);

        if (Fits(edited))
        {
            var lastInsert = recordsInsert ? place + 1 : 0;
            var runLength = continues ? Math.Min(leaf.RunLength + 1, _pool.RunThreshold) : 0;

            Replace(level, WriteLeaf(edited, 0, edited.Count, lastInsert, runLength));

            return;
        }

        var atTheInsertPoint = continues && leaf.RunLength >= _pool.RunThreshold;
        var split = atTheInsertPoint ? RunSplitOf(edited) : SplitOf(edited);
        var leftInsert = recordsInsert && place < split ? place + 1 : 0;
        var rightInsert = recordsInsert && place >= split ? place - split + 1 : 0;
        var left = WriteLeaf(edited, 0, split, leftInsert, runLength: 0);
        var right = WriteLeaf(edited, split, edited.Count, rightInsert, runLength: 0);
        var separator = atTheInsertPoint ? SeparatorOf(edited.At(split - 1), edited.At(split)) : NodeAt(right).EntryAt(0);

        InsertIntoParent(level - 1, left, right, separator);
    }

    private bool Fits(scoped in EditedLeaf edited) => BytesOf(edited) <= LeafCapacity;

    // The bytes the entries of the leaf take with their offsets: those of the leaf it copies, with the one
    // change.
    private int BytesOf(scoped in EditedLeaf edited) => edited.Bytes(OffsetBytes);

    // Where a leaf that does not fit splits: the first entry of the second half, so that the first holds
    // half of the bytes or less, and each holds one entry at least. Each half fits a node, since a leaf
    // holds four of the widest entries at least (IndexLayout.LeastEntriesPerNode).
    private int SplitOf(scoped in EditedLeaf edited)
    {
        var half = BytesOf(edited) / 2;
        var bytes = 0;
        var split = 0;

        while (split < edited.Count - 1 && bytes + edited.At(split).Length + OffsetBytes <= half)
        {
            bytes += edited.At(split).Length + OffsetBytes;
            split++;
        }

        return Math.Max(split, 1);
    }

    // Where a leaf that is not the last splits when an insert continues its run at the threshold and does not
    // fit it, at the place p of the new entry: after it when the entries before it and it fit a leaf (form A),
    // otherwise before it (form B), so that the part the run leaves behind is as full as it can be and the
    // entries after the run move into a leaf of their own. A continuation has p of 1 at least, so the first
    // part of form B holds an entry; at p equal to the count of the leaf the edited leaf does not fit, so
    // that is form B, the leaf rewritten whole and the new entry alone in the second part. Form A therefore
    // has entries after p in its second part, and in form B the second part holds the new entry and fewer
    // bytes than it beside it, below two widest entries, which a leaf fits (IndexLayout.LeastEntriesPerNode).
    private int RunSplitOf(scoped in EditedLeaf edited)
    {
        var bytes = 0;

        for (var place = 0; place <= edited.Place; place++)
        {
            bytes += edited.At(place).Length + OffsetBytes;
        }

        return bytes <= LeafCapacity ? edited.Place + 1 : edited.Place;
    }

    // Writes the entries from first to end of the edited leaf into a new leaf, with the record given, and
    // returns it.
    private ArenaAddress WriteLeaf(scoped in EditedLeaf edited, int first, int end, int lastInsert, int runLength)
    {
        var leaf = TakeNode(out var payload);
        var writer = new NodeWriter(_layout, payload, 0, end - first);

        edited.CopyTo(ref writer, first, end);
        Complete(ref writer, leaf, lastInsert, runLength);

        return leaf;
    }

    // The child that the path took in the inner node of the level was split into left and right, divided
    // by the separator: the node gets one separator and one child more, by a copy, or is split itself and
    // gives its middle separator to its parent; above the root, a new root takes the two (ordered-index.md,
    // "Writes"). Left may be the child itself, unchanged, when only right is new.
    private void InsertIntoParent(int level, ArenaAddress left, ArenaAddress right, ReadOnlySpan<byte> separator)
    {
        if (level < 0)
        {
            GrowRoot(left, right, separator);

            return;
        }

        var parentAddress = _path[level];
        var parent = NodeAt(parentAddress);
        var grown = new GrownInner(parent, _slots[level], separator, left, right);

        Replaced(parentAddress, parent);

        if (InnerBytesOf(grown, 0, grown.Count) <= _layout.PayloadBytes - NodeHeader.Size - IndexLayout.ChildBytes)
        {
            Replace(level, WriteInner(grown, 0, grown.Count));

            return;
        }

        var middle = InnerSplitOf(grown);
        var newLeft = WriteInner(grown, 0, middle);
        var newRight = WriteInner(grown, middle + 1, grown.Count);

        InsertIntoParent(level - 1, newLeft, newRight, grown.SeparatorAt(middle));
    }

    // The root was split into left and right, divided by the separator: a new root above them takes the two,
    // and the tree is a level higher. Not inlined, so that InsertIntoParent, which every split of a leaf runs,
    // inlines the walk of the separators of the parent and the store of its copy instead, and only the rare
    // split of the root makes this call (JIT listing at full optimization).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowRoot(ArenaAddress left, ArenaAddress right, ReadOnlySpan<byte> separator)
    {
        var root = TakeNode(out var payload);
        var writer = new NodeWriter(_layout, payload, _height, 1);

        writer.AddChild(left);
        writer.AddChild(right);
        writer.Add(separator);
        Complete(ref writer, root, lastInsert: 0, runLength: 0);
        StoreRoot(root);
        _height++;
    }

    // The bytes the separators from first to end of an inner node take with their offsets and the child
    // after each; the first child is not counted.
    private int InnerBytesOf(scoped in GrownInner grown, int first, int end)
    {
        var bytes = 0;

        for (var place = first; place < end; place++)
        {
            bytes += grown.SeparatorAt(place).Length + OffsetBytes + IndexLayout.ChildBytes;
        }

        return bytes;
    }

    // The separator that goes up when an inner node splits: one in the middle of the bytes, with one
    // separator at least on each side. A full inner node holds four of the widest separators at least, so
    // each half fits.
    private int InnerSplitOf(scoped in GrownInner grown)
    {
        var half = InnerBytesOf(grown, 0, grown.Count) / 2;
        var bytes = 0;
        var middle = 0;

        while (middle < grown.Count - 2 && bytes + grown.SeparatorAt(middle).Length + OffsetBytes + IndexLayout.ChildBytes <= half)
        {
            bytes += grown.SeparatorAt(middle).Length + OffsetBytes + IndexLayout.ChildBytes;
            middle++;
        }

        return Math.Max(middle, 1);
    }

    // Writes the separators from first to end of the grown inner node, with the children from first to
    // end, into a new inner node, and returns it.
    private ArenaAddress WriteInner(scoped in GrownInner grown, int first, int end)
    {
        var inner = TakeNode(out var payload);
        var writer = new NodeWriter(_layout, payload, grown.Level, end - first);

        for (var place = first; place < end; place++)
        {
            writer.Add(grown.SeparatorAt(place));
        }

        for (var child = first; child <= end; child++)
        {
            writer.AddChild(grown.ChildAt(child));
        }

        Complete(ref writer, inner, lastInsert: 0, runLength: 0);

        return inner;
    }

    // A leaf of the level left with few bytes after a remove merges with a neighbour under the same
    // parent when both fit three quarters of a leaf, and the parent loses the separator between them; the
    // merged leaf keeps no record. False, with nothing changed, when no neighbour is small enough.
    private bool TryMergeLeaf(int level, ArenaAddress leafAddress, scoped in EditedLeaf edited)
    {
        var parent = NodeAt(_path[level - 1]);
        var slot = _slots[level - 1];
        var neighbourSlot = slot > 0 ? slot - 1 : slot < parent.Count ? slot + 1 : -1;

        if (neighbourSlot < 0)
        {
            return false;
        }

        var neighbourAddress = parent.ChildAt(neighbourSlot);
        var neighbour = NodeAt(neighbourAddress);

        if (neighbour.UsedBytes + BytesOf(edited) > 3 * LeafCapacity / 4)
        {
            return false;
        }

        var merged = TakeNode(out var payload);
        var writer = new NodeWriter(_layout, payload, 0, neighbour.Count + edited.Count);

        if (neighbourSlot < slot)
        {
            writer.AddRange(neighbour, 0, neighbour.Count);
        }

        edited.CopyTo(ref writer, 0, edited.Count);

        if (neighbourSlot > slot)
        {
            writer.AddRange(neighbour, 0, neighbour.Count);
        }

        Complete(ref writer, merged, lastInsert: 0, runLength: 0);
        Replaced(leafAddress, edited.Leaf);
        Replaced(neighbourAddress, neighbour);

        // The second of the two children goes away, and the merged node takes the place of the first.
        WithoutChild(level - 1, Math.Max(slot, neighbourSlot), merged);

        return true;
    }

    // The child that the path took in the inner node of the level goes away: a node left without
    // children goes away from its own parent, and a tree left without a node has none; otherwise the
    // node loses the child and a separator beside it (WithoutChild).
    private void RemoveChild(int level)
    {
        var parentAddress = _path[level];
        var parent = NodeAt(parentAddress);

        if (parent.Count > 0)
        {
            WithoutChild(level, _slots[level], merged: default);

            return;
        }

        Replaced(parentAddress, parent);

        if (level == 0)
        {
            StoreRoot(default);
            _height = 0;
        }
        else
        {
            RemoveChild(level - 1);
        }
    }

    // The inner node of the level, which has a separator at least, loses the child at the place given and
    // the separator before it, or after it for the first child: it is copied without the two, and with
    // the merged node in place of the child before it, when two children were merged (TryMergeLeaf); a
    // root left with one child gives way to that child.
    private void WithoutChild(int level, int gone, ArenaAddress merged)
    {
        var parentAddress = _path[level];
        var parent = NodeAt(parentAddress);
        var separator = gone > 0 ? gone - 1 : 0;
        // The child beside the one that goes, at which the merged node goes after a merge, and the child a
        // root left with one child keeps. In a removal kept is that child itself, written over itself.
        var beside = gone > 0 ? gone - 1 : 1;
        var kept = merged.IsNull ? parent.ChildAt(beside) : merged;

        Replaced(parentAddress, parent);

        if (parent.Count == 1 && level == 0)
        {
            StoreRoot(kept);
            _height--;

            return;
        }

        var copy = TakeNode(out var payload);
        var writer = new NodeWriter(_layout, payload, parent.Level, parent.Count - 1);

        for (var place = 0; place < parent.Count; place++)
        {
            if (place != separator)
            {
                writer.Add(parent.EntryAt(place));
            }
        }

        for (var child = 0; child <= parent.Count; child++)
        {
            if (child == beside)
            {
                writer.AddChild(kept);
            }
            else if (child != gone)
            {
                writer.AddChild(parent.ChildAt(child));
            }
        }

        Complete(ref writer, copy, lastInsert: 0, runLength: 0);
        Replace(level, copy);
    }

    // The one store that publishes a new node of the level: into its parent on the path, which is live
    // and not copied, or into the root of the tree.
    private void Replace(int level, ArenaAddress node)
    {
        if (level == 0)
        {
            StoreRoot(node);
        }
        else
        {
            NodeAt(_path[level - 1]).PublishChild(_slots[level - 1], node);
        }
    }

    // The node of the tree at the address given, which the caller has read, is replaced by the publication:
    // it leaves the tree, as the pool counts its levels (NodePool.Removed), and is retired after the store.
    private void Replaced(ArenaAddress address, scoped in IndexNode node)
    {
        _pool.Removed(node.Level, node.UsedBytes, node.RunLength);
        _replaced[_replacedCount++] = address;
    }

    // A node of the reservation, live from now on, with its payload, which the caller writes whole; nothing
    // reaches it before the store that publishes it.
    private ArenaAddress TakeNode(out Span<byte> payload) => _pool.Take(out payload);

    // Writes the header of a node the writer has filled, with the record of a leaf given, 0 and 0 for none and
    // for an inner node, and takes the references of its shared keys; the node is in the tree from now on, as
    // the pool counts its levels (NodePool.Added). Inlined, so that writing a node makes no call for it but
    // those two (JIT listing at full optimization).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Complete(ref NodeWriter writer, ArenaAddress node, int lastInsert, int runLength)
    {
        writer.Complete(lastInsert, runLength);
        NodeStorage.TakeReferences(_arena, _layout, node);
        _pool.Added(writer.Level, writer.UsedBytes, runLength);
    }

    // The text entries the shared keys of an entry to be added reference are published before the node
    // that holds the entry: they belong to a root that is published after it (Entities.ChangePublisher).
    private void PublishTexts(ReadOnlySpan<byte> entry)
    {
        if (!_layout.HasText)
        {
            return;
        }

        foreach (var descriptor in _layout.SharedKeysOf(entry))
        {
            _arena.Texts.Publish(descriptor.Location);
        }
    }

    // The root, loaded with acquire semantics (see the class).
    private ArenaAddress LoadRoot()
    {
        var root = Volatile.Read(ref _root);

        return Unsafe.As<ulong, ArenaAddress>(ref root);
    }

    // The store that publishes a new root, with release semantics.
    private void StoreRoot(ArenaAddress root) => Volatile.Write(ref _root, root.Value);

    private IndexNode NodeAt(ArenaAddress node) => new(_layout, _arena.Payload(node));

    // The child of an inner node whose range holds the entry: the number of separators at or below it. For
    // the publishing thread.
    private int ChildOf(scoped in IndexNode node, ReadOnlySpan<byte> entry) => EntriesBelow(node, entry, equalBelow: true);

    // The place of the first entry of a leaf at or after the entry: the number of entries below it. For the
    // publishing thread.
    private int FirstAtOrAfter(scoped in IndexNode leaf, ReadOnlySpan<byte> entry) => EntriesBelow(leaf, entry, equalBelow: false);

    // The binary search over the entries or the separators of a node by a search key: how many lie below
    // the probe, with those equal to it counted below when equalBelow is true. It and the search by an
    // entry below are one search written for each kind of probe, since a body shared between them would
    // need an interface, a generic or a delegate.
    private int EntriesBelow(scoped in IndexNode node, scoped in SearchKey probe, bool equalBelow)
    {
        // An entry counts below the probe when the order of the probe against it is at least this: 1, the
        // probe after the entry, or 0 when an entry equal to the probe counts below as well. A threshold, so
        // that each probe of the search tests the order once (JIT listing at full optimization).
        var least = equalBelow ? 0 : 1;
        var low = 0;
        var high = node.Count;

        while (low < high)
        {
            var middle = (low + high) >>> 1;

            if (_order.Compare(probe, node.EntryAt(middle)) >= least)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    // The same search by an entry.
    private int EntriesBelow(scoped in IndexNode node, ReadOnlySpan<byte> entry, bool equalBelow, ReadOnlySpan<byte[]> segments = default)
    {
        var least = equalBelow ? 0 : 1;
        var low = 0;
        var high = node.Count;

        while (low < high)
        {
            var middle = (low + high) >>> 1;

            if (_order.Compare(entry, node.EntryAt(middle), segments) >= least)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    // The entries of a leaf with one change, as the copy that publishes the change holds them: one entry
    // added at a place, replaced at a place, or taken away from a place.
    private readonly ref struct EditedLeaf
    {
        public const int Inserts = 1;

        public const int Replaces = 0;

        public const int Removes = -1;

        private readonly IndexNode _leaf;

        private readonly int _place;

        private readonly ReadOnlySpan<byte> _entry;

        private readonly int _change;

        public EditedLeaf(IndexNode leaf, int place, ReadOnlySpan<byte> entry, int change)
        {
            _leaf = leaf;
            _place = place;
            _entry = entry;
            _change = change;
        }

        public int Count => _leaf.Count + _change;

        // The leaf the change is made to, and the place of the change.
        public IndexNode Leaf => _leaf;

        public int Place => _place;

        public ReadOnlySpan<byte> At(int place) => _change switch
        {
            Inserts => place < _place ? _leaf.EntryAt(place) : place == _place ? _entry : _leaf.EntryAt(place - 1),
            Replaces => place == _place ? _entry : _leaf.EntryAt(place),
            _ => place < _place ? _leaf.EntryAt(place) : _leaf.EntryAt(place + 1),
        };

        // The bytes the entries take, each with the offset bytes given: those of the leaf, with the entry
        // added, replaced or taken away.
        public int Bytes(int offsetBytes)
        {
            var bytes = _leaf.UsedBytes;

            return _change switch
            {
                Inserts => bytes + _entry.Length + offsetBytes,
                Replaces => bytes + _entry.Length - _leaf.EntryAt(_place).Length,
                _ => bytes - _leaf.EntryAt(_place).Length - offsetBytes,
            };
        }

        // Writes the entries from first to end as the next entries of the writer: the entries of the leaf
        // before the place of the change as one block, the entry of the change, and the entries of the leaf
        // after it as one block (NodeWriter.AddRange).
        public void CopyTo(ref NodeWriter writer, int first, int end)
        {
            var before = Math.Min(end, _place);

            if (first < before)
            {
                writer.AddRange(_leaf, first, before);
            }

            if (_change != Removes && first <= _place && _place < end)
            {
                writer.Add(_entry);
            }

            // After the change, the entry at a place of the edited leaf is the leaf's one place before it
            // for an insert, at it for a replace, and one place after it for a remove.
            var after = Math.Max(first, _change == Removes ? _place : _place + 1);

            if (after < end)
            {
                writer.AddRange(_leaf, after - _change, end - _change);
            }
        }
    }

    // The separators and children of an inner node whose child at a place was split into left and right
    // by a separator: one separator more at that place, and the two in place of the child.
    private readonly ref struct GrownInner
    {
        private readonly IndexNode _node;

        private readonly int _slot;

        private readonly ReadOnlySpan<byte> _separator;

        private readonly ArenaAddress _left;

        private readonly ArenaAddress _right;

        public GrownInner(IndexNode node, int slot, ReadOnlySpan<byte> separator, ArenaAddress left, ArenaAddress right)
        {
            _node = node;
            _slot = slot;
            _separator = separator;
            _left = left;
            _right = right;
        }

        // The separators; the children are one more.
        public int Count => _node.Count + 1;

        public int Level => _node.Level;

        public ReadOnlySpan<byte> SeparatorAt(int place) =>
            place < _slot ? _node.EntryAt(place) : place == _slot ? _separator : _node.EntryAt(place - 1);

        public ArenaAddress ChildAt(int place) =>
            place < _slot ? _node.ChildAt(place) : place == _slot ? _left : place == _slot + 1 ? _right : _node.ChildAt(place - 1);
    }
}
