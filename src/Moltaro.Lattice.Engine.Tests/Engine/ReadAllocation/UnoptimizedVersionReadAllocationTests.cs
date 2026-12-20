namespace Moltaro.Lattice.Engine.Tests.Engine.ReadAllocation;

// Runs the reads of VersionReadAllocationTests in a process of its own without the precompiled code of the runtime's
// libraries (DOTNET_ReadyToRun=0) and with the counting of calls put off (DOTNET_TC_CallCountingDelayMs), so the reads
// run code the runtime has not optimized: LatticeRevision.ToString must not format through a helper that boxes there.
public sealed class UnoptimizedVersionReadAllocationTests
{
    private static readonly TimeSpan RunBound = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task A_read_by_key_of_an_entity_with_a_version_allocates_what_it_returns_and_nothing_else_before_the_runtime_optimizes_its_code()
    {
        var start = TestApplication.ForMethod($"{typeof(VersionReadAllocationTests).FullName}.{nameof(VersionReadAllocationTests.Read_by_key_through_a_class_allocates_the_returned_object_its_text_and_the_text_of_a_String_version)}");
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add($"{typeof(VersionReadAllocationTests).FullName}.{nameof(VersionReadAllocationTests.Read_by_key_by_name_allocates_the_returned_record_what_it_holds_and_the_filled_version)}");
        start.Environment["DOTNET_ReadyToRun"] = "0";
        start.Environment["DOTNET_TC_CallCountingDelayMs"] = "600000";

        await TestApplication.RunAsync(start, cases: 4, RunBound);
    }
}
