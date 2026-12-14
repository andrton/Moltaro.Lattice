using System.Diagnostics;
using System.Numerics;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Ordered;

namespace Moltaro.Lattice.Engine.Indexes;

// The build of the tree in one pass over its sorted entries, once a node has loaded (docs/design/ordered-index.md,
// "The build after a load"). Modelled on, not adapted from, PostgreSQL nbtsort.c (PostgreSQL License, REL_17_STABLE
// at commit 9ae6f45c3780b07350af293fcfcaaafadc5d263a); no code is ported.
internal sealed partial class OrderedTree
{
    // Under the lock of the writes, before the node is ready: builds the tree, which holds no node and has reserved
    // nothing, from one entry at least, given in its order. Leaves are filled whole from the left; the first entry
    // below each node but the first of its level goes up as the separator before it; the right edge is finished
    // last. BudgetRefusedException when the arena cannot hold a node; every node taken is freed then.
    public void Build(SortedEntries entries)
    {
        Debug.Assert(_root == 0 && ReservedNodes == 0, $"The index {_layout.Index.Name} is built twice, or after a write.");

        // A parent but the last of its level holds four separators at least, so each level has at most half the
        // nodes of the one below: at most Log2(count) + 2 levels, and one more is looked at above the root.
        var levels = BitOperations.Log2((uint)entries.Count) + 3;
        var waiting = new WaitingNodes(levels, ((_layout.PayloadBytes - NodeHeader.Size) / IndexLayout.ChildBytes) + 1);

        _pool.HoldLevels(levels);

        try
        {
            var first = 0;
            var bytes = 0;

            for (var place = 0; place < entries.Count; place++)
            {
                var size = entries.At(place).Length + OffsetBytes;

                if (bytes + size > LeafCapacity)
                {
                    AddWaiting(waiting, entries, 0, BuildLeaf(entries, first, place), first);
                    first = place;
                    bytes = 0;
                }

                bytes += size;
            }

            AddWaiting(waiting, entries, 0, BuildLeaf(entries, first, entries.Count), first);

            var level = 0;

            while (waiting.Count(level + 1) != 0 || waiting.Count(level) != 1)
            {
                BuildParent(waiting, entries, level, waiting.Count(level));
                level++;
            }

            _height = level + 1;
            StoreRoot(waiting.Node(level, 0));
            _pool.AfterBuild(_height, Room());
        }
        catch
        {
            for (var level = 0; level < levels; level++)
            {
                for (var place = 0; place < waiting.Count(level); place++)
                {
                    FreeBuilt(waiting.Node(level, place));
                }
            }

            throw;
        }
    }

    // A complete node of the level, the first entry below which is at the place first, waits for its parent. When
    // the separators of the nodes waiting do not fit one node with it, those before it get their parent first.
    private void AddWaiting(WaitingNodes waiting, SortedEntries entries, int level, ArenaAddress node, int first)
    {
        var before = waiting.Count(level);
        var separator = before == 0 ? 0 : entries.At(first).Length + OffsetBytes + IndexLayout.ChildBytes;

        waiting.Add(level, node, first, separator);

        if (waiting.Bytes(level) > _layout.PayloadBytes - NodeHeader.Size - IndexLayout.ChildBytes)
        {
            BuildParent(waiting, entries, level, before);
        }
    }

    // The parent of the first nodes waiting at the level, as many as given, which then waits in its turn.
    private void BuildParent(WaitingNodes waiting, SortedEntries entries, int level, int children)
    {
        var node = AllocateBuilt(out var payload);
        var writer = new NodeWriter(_layout, payload, level + 1, children - 1);

        for (var child = 1; child < children; child++)
        {
            writer.Add(entries.At(waiting.First(level, child)));
        }

        for (var child = 0; child < children; child++)
        {
            writer.AddChild(waiting.Node(level, child));
        }

        Complete(ref writer, node, lastInsert: 0, runLength: 0);

        var first = waiting.First(level, 0);

        waiting.Take(level, children);
        AddWaiting(waiting, entries, level + 1, node, first);
    }

    // A leaf of the entries from the place first to the place end, with no record of a run.
    private ArenaAddress BuildLeaf(SortedEntries entries, int first, int end)
    {
        var node = AllocateBuilt(out var payload);
        var writer = new NodeWriter(_layout, payload, 0, end - first);

        for (var place = first; place < end; place++)
        {
            writer.Add(entries.At(place));
        }

        Complete(ref writer, node, lastInsert: 0, runLength: 0);

        return node;
    }

    // A node of the build, live, which no reader reaches before the root is stored.
    private ArenaAddress AllocateBuilt(out Span<byte> payload)
    {
        if (!_arena.TryAllocatePrepared(_layout.PayloadBytes, BlockKindEnum.IndexNode, default, out var node))
        {
            throw new BudgetRefusedException(LatticeLimitEnum.Memory);
        }

        _arena.Publish(node);
        payload = _arena.Payload(node);

        return node;
    }

    // A node of a build that failed, with every node below it.
    private void FreeBuilt(ArenaAddress address)
    {
        var node = NodeAt(address);

        if (!node.IsLeaf)
        {
            for (var child = 0; child <= node.Count; child++)
            {
                FreeBuilt(node.ChildAt(child));
            }
        }

        _pool.Removed(node.Level, node.UsedBytes, node.RunLength);
        NodeStorage.Free(_arena, _layout, address);
    }

    // The complete nodes of each level that wait for their parent, with the place of the first entry below each,
    // as nbtsort.c keeps the open page of each level; a node waits from the moment it is complete, so that a
    // failed build finds every node it took here. Managed room for each level, as the path of a descent is.
    private sealed class WaitingNodes(int levels, int width)
    {
        private readonly ArenaAddress[] _nodes = new ArenaAddress[levels * width];

        private readonly int[] _firsts = new int[levels * width];

        private readonly int[] _counts = new int[levels];

        // The bytes the separators of the nodes waiting at each level take in their parent.
        private readonly int[] _bytes = new int[levels];

        public int Count(int level) => _counts[level];

        public int Bytes(int level) => _bytes[level];

        public ArenaAddress Node(int level, int place) => _nodes[(level * width) + place];

        public int First(int level, int place) => _firsts[(level * width) + place];

        public void Add(int level, ArenaAddress node, int first, int separatorBytes)
        {
            var place = (level * width) + _counts[level];

            _nodes[place] = node;
            _firsts[place] = first;
            _counts[level]++;
            _bytes[level] += separatorBytes;
        }

        // The first nodes of the level, as many as given, have their parent; at most one is left, and waits first.
        public void Take(int level, int count)
        {
            var left = _counts[level] - count;

            Debug.Assert(left <= 1, "A parent takes every node waiting at its level but the last one.");

            if (left == 1)
            {
                _nodes[level * width] = _nodes[(level * width) + count];
                _firsts[level * width] = _firsts[(level * width) + count];
            }

            _counts[level] = left;
            _bytes[level] = 0;
        }
    }
}
