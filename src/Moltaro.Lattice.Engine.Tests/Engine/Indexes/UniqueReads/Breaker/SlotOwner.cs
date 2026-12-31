namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Breaker;

// The relay that has a slot and its turn (RelaySchema.TurnOf); the default for a slot nobody has.
internal readonly record struct SlotOwner(long Id, long Turn)
{
    public override string ToString() => Id == 0 ? "nobody" : $"relay {Id} of write {Turn / 1_000}, member {Turn % 1_000}";
}
