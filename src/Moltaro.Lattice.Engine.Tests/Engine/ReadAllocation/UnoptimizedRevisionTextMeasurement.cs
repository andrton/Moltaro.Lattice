using static Moltaro.Lattice.Engine.Tests.ManagedAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.ReadAllocation;

// The measurement that UnoptimizedRevisionTextAllocationTests runs in a process of its own and no ordinary run
// executes, in the test collection of the tests that measure managed allocation.
[Collection<ManagedAllocationCollection>]
public sealed class UnoptimizedRevisionTextMeasurement
{
    [Fact(Explicit = true)]
    public void The_text_of_a_revision_allocates_only_the_string_measured_where_the_code_is_not_optimized()
    {
        var revision = LatticeRevision.Parse("0123456789abcdef0123456789abcdef");

        Assert.Equal(Measure(() => new string(' ', 32)), Measure(() => revision.ToString()));
    }
}
