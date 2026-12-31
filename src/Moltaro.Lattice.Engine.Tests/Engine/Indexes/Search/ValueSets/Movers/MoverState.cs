using Moltaro.Lattice.TestSupport.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Movers;

// One state of a Mover, as the model of the movers holds it.
internal sealed record MoverState(long Id, int? Group, string? Tag, long? Number, int? Slot, long Version)
{
    public static MoverState Of(Mover mover) => new(mover.Id, mover.Group, mover.Tag, mover.Number, mover.Slot, mover.Version);

    public Mover ToEntity() => new() { Id = Id, Group = Group, Tag = Tag, Number = Number, Slot = Slot, Version = Version };

    public object? this[MoverPartEnum part] => part switch
    {
        MoverPartEnum.Group => Group,
        MoverPartEnum.Tag => Tag,
        MoverPartEnum.Number => Number,
        _ => Slot,
    };
}
