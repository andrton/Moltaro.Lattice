using static Moltaro.Lattice.Engine.Tests.ManagedAllocation;

namespace Moltaro.Lattice.Engine.Tests.Engine.ReadAllocation;

// Runs the measurement below in a process of its own without the precompiled code of the runtime's libraries
// (DOTNET_ReadyToRun=0) and with the counting of calls put off (DOTNET_TC_CallCountingDelayMs), so it runs code the
// runtime has not optimized: LatticeRevision.ToString, the text a read gives a String version, must not format
// through a helper that boxes there.
[Collection<ManagedAllocationCollection>]
public sealed class UnoptimizedRevisionTextAllocationTests
{
    private static readonly TimeSpan RunBound = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task The_text_of_a_revision_allocates_only_the_string_before_the_runtime_optimizes_its_code()
    {
        var start = TestApplication.ForMethod($"{typeof(UnoptimizedRevisionTextAllocationTests).FullName}.{nameof(The_text_of_a_revision_allocates_only_the_string_measured_where_the_code_is_not_optimized)}");
        start.ArgumentList.Add("-explicit");
        start.ArgumentList.Add("only");
        start.Environment["DOTNET_ReadyToRun"] = "0";
        start.Environment["DOTNET_TC_CallCountingDelayMs"] = "600000";

        await TestApplication.RunAsync(start, cases: 1, RunBound);
    }

    // The measurement, which the test above runs in a process of its own and no ordinary run executes.
    [Fact(Explicit = true)]
    public void The_text_of_a_revision_allocates_only_the_string_measured_where_the_code_is_not_optimized()
    {
        var revision = LatticeRevision.Parse("0123456789abcdef0123456789abcdef");

        Assert.Equal(Measure(() => new string(' ', 32)), Measure(() => revision.ToString()));
    }
}
