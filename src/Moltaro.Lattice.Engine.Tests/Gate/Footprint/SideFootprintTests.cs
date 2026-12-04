using Moltaro.Lattice.Measurements.Footprint;

namespace Moltaro.Lattice.Engine.Tests.Gate.Footprint;

// The footprint of a side counts everything it retains (docs/design/performance-requirements.md,
// "Accepted retained data memory target"): the managed bytes beyond the baseline of the process and the
// native bytes granted, and its components, the same names on every side, add up to that total exactly;
// what the attribution does not name falls into a component of its own and never out of the report.
// Synthetic figures; no side is measured here.
public sealed class SideFootprintTests
{
    private static readonly Dictionary<FootprintComponentEnum, long> Attributed = new()
    {
        [FootprintComponentEnum.Data] = 500,
        [FootprintComponentEnum.Indexes] = 200,
        [FootprintComponentEnum.TextTables] = 40,
        [FootprintComponentEnum.ControlAndGateMetadata] = 30,
        [FootprintComponentEnum.UnusedCapacity] = 20,
        [FootprintComponentEnum.Reserve] = 10,
    };

    [Fact(Skip = GateHarness.NotBuilt)]
    public void The_total_is_the_managed_and_the_native_bytes_and_the_components_add_up_to_it()
    {
        var footprint = SideFootprint.Of("engine", FootprintPhaseEnum.AfterChurn, 400, 600, Attributed);

        Assert.Equal("engine", footprint.Side);
        Assert.Equal(FootprintPhaseEnum.AfterChurn, footprint.Phase);
        Assert.Equal(1_000, footprint.TotalBytes);
        Assert.Equal(footprint.TotalBytes, footprint.Components.Sum(component => component.Bytes));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void Every_component_is_named_once_in_order_and_what_the_attribution_leaves_is_other_managed()
    {
        var footprint = SideFootprint.Of("String", FootprintPhaseEnum.AfterLoad, 1_000, 0, Attributed);

        Assert.Equal(Enum.GetValues<FootprintComponentEnum>(), footprint.Components.Select(component => component.Kind));
        Assert.Equal(200, footprint.Components.Single(component => component.Kind == FootprintComponentEnum.OtherManaged).Bytes);
        Assert.Equal(500, footprint.Components.Single(component => component.Kind == FootprintComponentEnum.Data).Bytes);
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void A_kind_the_attribution_leaves_out_is_zero()
    {
        var footprint = SideFootprint.Of("Utf8", FootprintPhaseEnum.AfterLoad, 100, 0, new Dictionary<FootprintComponentEnum, long> { [FootprintComponentEnum.Data] = 100 });

        Assert.Equal(0, footprint.Components.Single(component => component.Kind == FootprintComponentEnum.Reserve).Bytes);
        Assert.Equal(0, footprint.Components.Single(component => component.Kind == FootprintComponentEnum.OtherManaged).Bytes);
        Assert.Equal(100, footprint.TotalBytes);
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void An_attribution_beyond_the_measured_total_is_refused()
    {
        Assert.Throws<ArgumentException>(() => SideFootprint.Of("engine", FootprintPhaseEnum.AfterLoad, 300, 499, Attributed));
    }

    [Fact(Skip = GateHarness.NotBuilt)]
    public void An_attribution_that_names_other_managed_itself_is_refused()
    {
        var attributed = new Dictionary<FootprintComponentEnum, long> { [FootprintComponentEnum.OtherManaged] = 1 };

        Assert.Throws<ArgumentException>(() => SideFootprint.Of("engine", FootprintPhaseEnum.AfterLoad, 10, 0, attributed));
    }
}
