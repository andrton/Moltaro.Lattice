namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;

// One state of a Mover, as the model of a probe holds it.
internal sealed record MoverState(long Id, int? Group, string? Tag, long? Number, int? Slot, long Version)
{
    public static MoverState Of(Mover mover) => new(mover.Id, mover.Group, mover.Tag, mover.Number, mover.Slot, mover.Version);

    public Mover ToEntity() => new() { Id = Id, Group = Group, Tag = Tag, Number = Number, Slot = Slot, Version = Version };

    public object? this[MoverPartEnum part] => part switch
    {
        MoverPartEnum.Group => Group,
        MoverPartEnum.Tag => Tag?.ToUpperInvariant(),
        MoverPartEnum.Number => Number,
        _ => Slot,
    };
}
