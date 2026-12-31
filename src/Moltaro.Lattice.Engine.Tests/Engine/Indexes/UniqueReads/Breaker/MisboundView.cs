using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Breaker;

// A view of Numbered that needs its number as a text.
internal readonly ref struct MisboundView : ILatticeEntityView<MisboundView, UniqueSchema.Numbered>
{
    private static readonly LatticeViewField[] Paths = [new("Id"), new("Number", LatticeFieldTypeEnum.String)];

    public static ReadOnlySpan<LatticeViewField> Fields => Paths;

    public static MisboundView Create(LatticeRecordView record, ReadOnlySpan<LatticeField> fields) => default;
}
