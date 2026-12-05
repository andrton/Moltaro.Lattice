using Moltaro.Lattice.Measurements.Footprint;

namespace Moltaro.Lattice.Engine.Tests.Gate.Footprint;

// The managed arrays of the engine are counted in a component by the exact name of their owner in the
// charge of the budget (EngineDatabase.InspectHeld): the text table in TextTables, the primary index and
// the secondary indexes in Indexes, the structures of control in ControlAndGateMetadata. An owner of no
// known name is refused, so that a new structure is never counted by a guess at its name.
public sealed class EngineFootprintTests
{
    [Theory]
    [InlineData("TextTable", nameof(FootprintComponentEnum.TextTables))]
    [InlineData("PrimaryIndex", nameof(FootprintComponentEnum.Indexes))]
    [InlineData("SecondaryIndex", nameof(FootprintComponentEnum.Indexes))]
    [InlineData("OrderedTree", nameof(FootprintComponentEnum.Indexes))]
    [InlineData("RootTable", nameof(FootprintComponentEnum.ControlAndGateMetadata))]
    [InlineData("Arena", nameof(FootprintComponentEnum.ControlAndGateMetadata))]
    [InlineData("RetiredQueue", nameof(FootprintComponentEnum.ControlAndGateMetadata))]
    [InlineData("RootFramer", nameof(FootprintComponentEnum.ControlAndGateMetadata))]
    public void An_array_is_counted_in_the_component_of_its_owner(string owner, string component)
    {
        Assert.Equal(Enum.Parse<FootprintComponentEnum>(component), EngineFootprint.ComponentOf(owner));
    }

    [Theory]
    [InlineData("SecondaryIndexes")]
    [InlineData("TextTables")]
    [InlineData("primaryindex")]
    public void An_owner_of_no_known_name_is_refused(string owner)
    {
        Assert.Throws<InvalidOperationException>(() => EngineFootprint.ComponentOf(owner));
    }
}
