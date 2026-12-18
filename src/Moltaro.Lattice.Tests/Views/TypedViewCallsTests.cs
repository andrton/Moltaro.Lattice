using Moltaro.Lattice.Tests.NestedValues;

namespace Moltaro.Lattice.Tests.Views;

public sealed class TypedViewCallsTests
{
    [Fact]
    public async Task A_typed_view_validates_the_key_session_and_viewer_at_the_call()
    {
        await using var database = await NestedSchema.OpenMasterAsync();
        var people = database.Set<Person>();

        Assert.Throws<ArgumentException>(() => people.TryView(7, static (PersonView _) => 1, out _));
        Assert.Throws<ArgumentException>(() => people.TryView("\ud800", 1, static (PersonView _, int number) => number, out _));
        Assert.Throws<ArgumentNullException>(() => people.TryView<string, PersonView, int>(null!, static _ => 1, out _));
        Assert.Throws<ArgumentNullException>(() => people.TryView<string, PersonView, int>("ada", null!, out _));
        Assert.Throws<ArgumentNullException>(() => people.TryView<string, PersonView, int, int>("ada", 1, null!, out _));
    }

    [Fact]
    public void An_optional_borrowed_value_uses_a_presence_bit_for_the_default_value()
    {
        var absent = default(LatticeOptionalView<LatticeListView>);
        Assert.False(absent.HasValue);
        Assert.Throws<InvalidOperationException>(static () => { _ = default(LatticeOptionalView<LatticeListView>).Value; });

        var present = new LatticeOptionalView<LatticeListView>(default);
        Assert.True(present.HasValue);
        _ = present.Value;
    }
}
