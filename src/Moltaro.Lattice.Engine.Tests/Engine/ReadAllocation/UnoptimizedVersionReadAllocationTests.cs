namespace Moltaro.Lattice.Engine.Tests.Engine.ReadAllocation;

// A read allocates the same before the runtime has optimized the code it runs: the runtime runs a method
// first in unoptimized or instrumented code and replaces it later, when the method has been called often
// enough, at a time no test controls. The reads of VersionReadAllocationTests run in a process of its own
// with the precompiled code of the runtime's libraries turned off (DOTNET_ReadyToRun=0), so that every
// method they reach, those of the libraries included, starts unoptimized, and with the counting of calls
// put off beyond the run (DOTNET_TC_CallCountingDelayMs), so that none is replaced while they run.
public sealed class UnoptimizedVersionReadAllocationTests
{
    private static readonly TimeSpan RunBound = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task A_read_by_key_of_a_version_allocates_what_it_returns_and_nothing_else_before_the_runtime_optimizes_its_code()
    {
        var start = TestApplication.ForMethod($"{typeof(VersionReadAllocationTests).FullName}.{nameof(VersionReadAllocationTests.Read_by_key_through_a_class_allocates_the_returned_object_its_text_and_the_text_of_a_String_version)}");
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add($"{typeof(VersionReadAllocationTests).FullName}.{nameof(VersionReadAllocationTests.Read_by_key_by_name_allocates_the_returned_record_what_it_holds_and_the_filled_version)}");
        start.Environment["DOTNET_ReadyToRun"] = "0";
        start.Environment["DOTNET_TC_CallCountingDelayMs"] = "600000";

        await TestApplication.RunAsync(start, cases: 4, RunBound);
    }
}
