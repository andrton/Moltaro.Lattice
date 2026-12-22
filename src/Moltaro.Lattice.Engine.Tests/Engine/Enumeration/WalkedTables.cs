using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Entities;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Hashing;

namespace Moltaro.Lattice.Engine.Tests.Engine.Enumeration;

// The tables of the primary index of an entity type that a pass walks, each in the words a walk reads to its end. A
// table a growth replaces is measured when the growth switch runs: it is never written again once the grown one is
// published, and the switch runs before it is retired (PrimaryIndex.Grow). The table in use is measured when asked.
// Growths run under the lock of the writes, on the thread that writes; the lock of the list orders them with a read
// of it.
internal sealed class WalkedTables
{
    private readonly List<long> _replaced = [];

    private readonly EngineDatabase _database;

    private readonly LatticeEntityType _entityType;

    private readonly PrimaryIndex _index;

    private IndexTable _table;

    private WalkedTables(EngineDatabase database, LatticeEntityType entityType)
    {
        _database = database;
        _entityType = entityType;
        _index = PrimaryIndexField.Of(database.Parts!.Tables.Stored((uint)entityType.Id));
        _table = _index.TableAndVersion(out _);
    }

    public int Growths
    {
        get
        {
            lock (_replaced)
            {
                return _replaced.Count;
            }
        }
    }

    // Counts from now on.
    public static WalkedTables From(EngineDatabase database, LatticeEntityType entityType)
    {
        var walked = new WalkedTables(database, entityType);

        database.ArmGrowthSwitch(entityType, walked.Grew);

        return walked;
    }

    // Those replaced, and the one in use, measured now.
    public List<long> Words()
    {
        lock (_replaced)
        {
            return [.. _replaced, WordsOf(_table)];
        }
    }

    private void Grew()
    {
        lock (_replaced)
        {
            _replaced.Add(WordsOf(_table));
            _table = _index.TableAndVersion(out _);
        }

        _database.ArmGrowthSwitch(_entityType, Grew);
    }

    // Of its main buckets, then of the overflow buckets it gave out.
    private static long WordsOf(IndexTable table)
    {
        var position = 0L;

        while (table.TryFindNext(ref position, long.MaxValue, out _, out _))
        {
        }

        return position;
    }
}
