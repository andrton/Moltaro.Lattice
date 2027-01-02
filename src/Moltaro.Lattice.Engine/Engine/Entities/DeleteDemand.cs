using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Entities;

// What one delete can take, and so what a master keeps for it (docs/design/write-path.md, "The refusal"): the bytes it
// charges, in the headroom (Storage.Budgeting.MemoryBudget), and the blocks of its index nodes, in the arena. Both are counted
// here and nowhere else. An index over fields takes a fixed part, held from the open on. An index over members takes a part
// for each member, so it follows the data: it rises before a write that needs more is published, and never falls.
internal sealed class DeleteDemand
{
    private readonly Arena _arena;

    // The entity types with an index over members. Each such index has one place in the two arrays below, in the order of the
    // types and, within a type, of EntityTable.MemberIndexes.
    private readonly EntityTable[] _tables;

    // What the reserve holds now, and what it has to hold for the write or the build under way.
    private readonly MemberDemand[] _held;

    private readonly MemberDemand[] _needed;

    // The payloads of the nodes of those indexes, each size once, and the blocks of each that the raise under way added.
    private readonly int[] _payloads;

    private readonly int[] _added;

    private DeleteDemand(Arena arena, EntityTable[] tables)
    {
        var overMembers = tables.SelectMany(table => table.MemberIndexes.ToArray()).ToList();

        _arena = arena;
        _tables = tables;
        _held = new MemberDemand[overMembers.Count];
        _needed = new MemberDemand[overMembers.Count];
        _payloads = [.. overMembers.Select(index => index.Layout.PayloadBytes).Distinct()];
        _added = new int[_payloads.Length];
    }

    // The bytes one delete of an entity type charges at most: its estimate, that of every write; the growth of the queue of
    // what is retired, empty after the drain of the resolution, by the root and by the places of each remove from an index,
    // at the most levels any tree has for an index over fields; and what it does to the indexes over members
    // (Indexes.MemberChange), the ordinal of every member among it. An index node is a block and is not charged.
    public static long BytesOf(int plainIndexes, ReadOnlySpan<MemberDemand> overMembers)
    {
        var places = 1 + (plainIndexes * NodePool.PlacesOfOneRemove(NodePool.MostLevelsOfAnyTree));
        var changes = overMembers.IsEmpty ? 0 : MemoryBudget.ArrayBytes<MemberChange>(overMembers.Length);

        foreach (var index in overMembers)
        {
            places += index.Members * NodePool.PlacesOfOneRemove(index.Levels);
            changes += MemoryBudget.ArrayBytes<int>(index.Members);
        }

        return BatchInputCharge.WriteBytes(0) + RetiredQueue<RetiredItem>.MostGrowthBytes(places) + changes;
    }

    // The blocks of one size one delete of an entity type takes at most: those of one remove from each index over fields, and
    // from each index over members as many times as an entity has members.
    private static long BlocksOf(EntityTable table, ReadOnlySpan<MemberDemand> overMembers, int payload)
    {
        var removes = 0L;

        foreach (var index in table.PlainIndexes)
        {
            removes += index.Layout.PayloadBytes == payload ? 1 : 0;
        }

        for (var place = 0; place < overMembers.Length; place++)
        {
            removes += table.MemberIndexes[place].Layout.PayloadBytes == payload ? overMembers[place].Members : 0;
        }

        return NodePool.NodesOfOneRemove * removes;
    }

    // For the build of a master, before any index has a node: the arena holds the blocks of a delete while no entity has a
    // member, of every size a node has. What is returned raises the reserve from then on; null when no index is over members.
    public static DeleteDemand? Hold(Arena arena, EntityTables tables)
    {
        foreach (var table in tables.InSchemaOrder)
        {
            var overMembers = new MemberDemand[table.MemberIndexes.Length];

            foreach (var payload in table.Indexes.ToArray().Select(index => index.Layout.PayloadBytes).Distinct())
            {
                arena.HoldNodeBlocks(payload, (int)BlocksOf(table, overMembers, payload));
            }
        }

        EntityTable[] withMembers = [.. tables.InSchemaOrder.Where(table => !table.MemberIndexes.IsEmpty)];

        return withMembers.Length == 0 ? null : new DeleteDemand(arena, withMembers);
    }

    // Under the lock of the writes, once everything else of the changes of one write is prepared and before any is published:
    // the reserve holds what a delete of every entity they leave takes. An entity counts by its members, also when the write
    // changes no entry, since a delete lists them all; and the trees by the levels they can have once what waits is
    // published. False, with the reserve as it was, when the memory cannot hold it.
    public bool TryRaiseFor(ReadOnlySpan<PreparedChange> changes)
    {
        var first = 0;

        foreach (var table in _tables)
        {
            var indexes = table.MemberIndexes;
            var needed = _needed.AsSpan(first, indexes.Length);
            var writes = false;

            foreach (ref readonly var change in changes)
            {
                if (!ReferenceEquals(change.Table, table) || change.Root.IsNull)
                {
                    continue;
                }

                for (var index = 0; index < indexes.Length; index++)
                {
                    needed[index].Members = Math.Max(needed[index].Members, indexes[index].MembersOf(change.Root));
                }

                writes = true;
            }

            for (var index = 0; writes && index < indexes.Length; index++)
            {
                needed[index].Levels = Math.Max(needed[index].Levels, indexes[index].Tree.MostLevelsOnceWritten);
            }

            first += indexes.Length;
        }

        return TryRaise();
    }

    // Under the lock of the writes, once the indexes are built from the roots of a load: the reserve holds what a delete of any
    // entity loaded takes. BudgetRefusedException when the memory cannot hold it.
    public void RaiseAfterBuild()
    {
        var place = 0;

        foreach (var table in _tables)
        {
            foreach (var index in table.MemberIndexes)
            {
                _needed[place++] = new MemberDemand { Members = index.MostMembersBuilt, Levels = index.Tree.Height };
            }
        }

        if (!TryRaise())
        {
            throw new BudgetRefusedException(LatticeLimitEnum.Memory);
        }
    }

    private bool TryRaise()
    {
        if (_needed.AsSpan().SequenceEqual(_held))
        {
            return true;
        }

        var raised = false;

        try
        {
            raised = TryTake();

            return raised;
        }
        finally
        {
            var (from, to) = raised ? (_needed, _held) : (_held, _needed);

            from.CopyTo(to, 0);
        }
    }

    // Takes what the reserve lacks, the bytes and then the blocks, size by size; gives all of it back when one is refused.
    private bool TryTake()
    {
        var budget = _arena.Budget;
        var bytes = Math.Max(0, MostBytes() - budget.DeleteReserve);

        if (!budget.TryRaiseDeleteReserve(bytes))
        {
            return false;
        }

        var sizes = 0;

        try
        {
            while (sizes < _payloads.Length && _arena.TryRaiseHeld(_payloads[sizes], MostBlocks(_payloads[sizes]), out _added[sizes]))
            {
                sizes++;
            }

            return sizes == _payloads.Length;
        }
        finally
        {
            if (sizes < _payloads.Length)
            {
                for (var size = 0; size < sizes; size++)
                {
                    _arena.LowerHeld(_payloads[size], _added[size]);
                }

                budget.LowerDeleteReserve(bytes);
            }
        }
    }

    // A delete is of one entity type, so the reserve is what the type that needs most needs.
    private long MostBytes()
    {
        var most = 0L;
        var first = 0;

        foreach (var table in _tables)
        {
            most = Math.Max(most, BytesOf(table.PlainIndexes.Length, _needed.AsSpan(first, table.MemberIndexes.Length)));
            first += table.MemberIndexes.Length;
        }

        return most;
    }

    private long MostBlocks(int payload)
    {
        var most = 0L;
        var first = 0;

        foreach (var table in _tables)
        {
            most = Math.Max(most, BlocksOf(table, _needed.AsSpan(first, table.MemberIndexes.Length), payload));
            first += table.MemberIndexes.Length;
        }

        return most;
    }
}
