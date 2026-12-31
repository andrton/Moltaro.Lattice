using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.EveryType;

// The view of EveryEntity through its class for any type of key, written by hand since the generator makes one for a closed
// class only.
internal readonly ref struct EveryView<TKey> : ILatticeEntityView<EveryView<TKey>, EveryEntity<TKey>>
    where TKey : notnull
{
    private static readonly LatticeViewField[] Paths =
        [new("Id"), new("Home"), .. EveryField.All.Select(field => new LatticeViewField(field.Name))];

    private readonly LatticeRecordView _record;

    private EveryView(LatticeRecordView record)
    {
        _record = record;
    }

    public static ReadOnlySpan<LatticeViewField> Fields => Paths;

    public LatticeRecordView Record => _record;

    public static EveryView<TKey> Create(LatticeRecordView record, ReadOnlySpan<LatticeField> fields) => new(record);
}
