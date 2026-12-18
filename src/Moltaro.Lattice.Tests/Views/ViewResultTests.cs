using Moltaro.Lattice.Tests.NestedValues;

namespace Moltaro.Lattice.Tests.Views;

public sealed class ViewResultTests
{
    [Fact]
    public async Task A_null_callback_result_is_a_hit_and_an_absent_key_skips_the_callback()
    {
        await using var database = await NestedSchema.OpenMasterAsync();
        await database.Set<Person>().InsertAsync(NestedSchema.Full("ada"));
        var people = database.Set("Person");
        var calls = 0;
        LatticeViewFunc<LatticeRecordView, string?> viewer = _ =>
        {
            calls++;
            return null;
        };

        Assert.True(people.TryView("ada", viewer, out var hit));
        Assert.Null(hit);
        Assert.False(people.TryView("absent", viewer, out var miss));
        Assert.Null(miss);
        Assert.Equal(1, calls);
    }
}
