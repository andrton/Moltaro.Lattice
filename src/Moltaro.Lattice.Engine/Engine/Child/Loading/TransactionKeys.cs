using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Hashing;

namespace Moltaro.Lattice.Engine.Child.Loading;

// The keys the effects of the transaction a child applies name, compared as one entity by
// Entities.EntityComparer, so that it names each once (ReceivedChanges). It stays between the transactions,
// so it is kept in a ChargedSet, publication scratch charged to the budget of the child by the bytes of its
// array. Only the thread that applies uses it, under the lock of the writes of the child, and empties it for
// the next transaction (Clear).
internal sealed class TransactionKeys
{
    private readonly MemoryBudget _budget;
    private long _keyBytes;
    private readonly ChargedSet<(EntityTable Table, EntityKey Key)> _keys;

    // The set of a child with room for capacity entities, charged to the budget; BudgetRefusedException
    // when the budget cannot hold its array.
    public TransactionKeys(int capacity, MemoryBudget budget)
    {
        _budget = budget;
        _keys = new ChargedSet<(EntityTable, EntityKey)>(EntityComparer.Instance, budget);
        _keys.EnsureCapacity(capacity);
    }

    public int Count => _keys.Count;

    // Adds the entity; false when the set holds it already.
    public bool TryAdd(EntityTable table, in EntityKey key)
    {
        if (!_keys.Add((table, key)))
        {
            return false;
        }

        // The prepared change shares this key. An attempt clears the set
        // even on refusal, so reserve only after the duplicate check.
        var bytes = key.CompositeBytes();
        if (bytes != 0)
        {
            _budget.Reserve(bytes);
            _keyBytes += bytes;
        }

        return true;
    }

    public bool Contains(EntityTable table, in EntityKey key) => _keys.Contains((table, key));

    // Empties the set and keeps its room.
    public void Clear()
    {
        _keys.Clear();
        ReleaseKeys();
    }

    // Empties the set and releases its room, for an owner that lets it go.
    public void Release()
    {
        _keys.Release();
        ReleaseKeys();
    }

    private void ReleaseKeys()
    {
        if (_keyBytes != 0)
        {
            _budget.Release(_keyBytes);
            _keyBytes = 0;
        }
    }

    public void ReportHeld(List<HeldArray> held) => _keys.ReportHeld(held);

    // For the tests of the engine: the charged set that holds the keys.
    internal ChargedSet<(EntityTable Table, EntityKey Key)> Set => _keys;
}
