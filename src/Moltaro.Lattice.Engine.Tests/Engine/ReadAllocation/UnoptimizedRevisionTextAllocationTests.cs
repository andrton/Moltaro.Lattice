using Moltaro.Lattice.Engine.Tests.Engine.Writes;

namespace Moltaro.Lattice.Engine.Tests.Engine.ReadAllocation;

// Runs UnoptimizedRevisionTextMeasurement in a process of its own without the precompiled code of the runtime's
// libraries (DOTNET_ReadyToRun=0) and with the counting of calls put off (DOTNET_TC_CallCountingDelayMs), so it runs
// code the runtime has not optimized: LatticeRevision.ToString must not format through a helper that boxes there.
// This test only waits for that process: it stays outside the region without garbage collection that a collection
// here would end (ManagedAllocationCollection), and runs alone, as HeadroomOnManyProcessorsTests does.
[Collection<WholeProcessAllocationCollection>]
public sealed class UnoptimizedRevisionTextAllocationTests
{
    private static readonly TimeSpan RunBound = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task The_text_of_a_revision_allocates_only_the_string_before_the_runtime_optimizes_its_code()
    {
        await TestApplication.RunAloneAsync(
            $"{typeof(UnoptimizedRevisionTextMeasurement).FullName}.{nameof(UnoptimizedRevisionTextMeasurement.The_text_of_a_revision_allocates_only_the_string_measured_where_the_code_is_not_optimized)}",
            cases: 1,
            RunBound,
            new Dictionary<string, string> { ["DOTNET_ReadyToRun"] = "0", ["DOTNET_TC_CallCountingDelayMs"] = "600000" });
    }
}
