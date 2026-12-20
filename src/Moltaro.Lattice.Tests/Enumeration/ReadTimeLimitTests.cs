using Moltaro.Lattice.TestSupport.Enumeration;

namespace Moltaro.Lattice.Tests.Enumeration;

// The time limit of a read, LatticeDatabaseOptions.ReadTimeLimit (its remarks), an option of the
// database only, as every limit of a read is: it counts the time inside the steps of a pass, added up
// over the pass, and not the time between two steps.
// - A caller that is slow between two steps does not use the limit up: with a pause longer than the
//   limit between the first two steps, every form of a pass completes. The passes of the two forms
//   take their first step, the caller pauses once for all of them, and each takes the rest.
// That a step which spends longer inside the engine than the limit fails the pass with ReadTime is
// stated by the tests of the engine, which can keep a step waiting inside it
// (ReadTimeInsideTheEngineTests in Moltaro.Lattice.Engine.Tests). Time passing is what these tests
// state, so they are the tests of the enumeration that wait for it: the limit is one that the few
// steps of a pass reach inside the engine only if the machine holds them up for two seconds, and the
// pause lasts a second longer than it (ReadTimes). Before it counts, a test takes every
// form of a pass once on a database without limits, so that the first step it times does not include
// compiling the code of a step.
public sealed class ReadTimeLimitTests
{
    private static readonly TimeSpan Pause = ReadTimes.BeyondTheLimit;

    [Fact]
    public async Task Caller_that_is_slow_between_two_steps_does_not_use_up_the_time_limit()
    {
        await WarmUpAsync();
        await using var database = await OpenAsync();
        var users = database.Set<User>();

        for (var id = 1L; id <= 3; id++)
        {
            await users.InsertAsync(new User { Id = id, Name = $"user {id}" });
        }

        var passes = EnumerationForms.All.Select(form => UserPass.Of(database, form).GetAsyncEnumerator()).ToList();
        var returned = passes.Select(_ => new List<long>()).ToList();

        for (var pass = 0; pass < passes.Count; pass++)
        {
            if (await passes[pass].MoveNextAsync())
            {
                returned[pass].Add(passes[pass].Current.Id);
            }
        }

        await Task.Delay(Pause);

        for (var pass = 0; pass < passes.Count; pass++)
        {
            while (await passes[pass].MoveNextAsync())
            {
                returned[pass].Add(passes[pass].Current.Id);
            }

            await passes[pass].DisposeAsync();

            Assert.Equal([1L, 2L, 3L], returned[pass].Order());
        }
    }

    // Takes every form of a pass on a database without limits.
    private static async Task WarmUpAsync()
    {
        await using var database = await TestDatabases.OpenMasterAsync();
        await database.Set<User>().InsertAsync(new User { Id = 1, Name = "Ada" });

        foreach (var form in EnumerationForms.All)
        {
            Assert.Single(await UserPass.Of(database, form).ToListAsync());
        }
    }

    // A master of the engine whose options limit the time of a read.
    private static ValueTask<ILatticeDatabase> OpenAsync() => TestDatabases.OpenAsync(new LatticeDatabaseOptions
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = TestData.Schema,
        ReadTimeLimit = ReadTimes.Limit,
    });
}
