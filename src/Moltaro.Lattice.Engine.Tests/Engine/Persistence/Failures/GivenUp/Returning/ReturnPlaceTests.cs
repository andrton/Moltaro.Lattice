using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Returning;

// A provider may complete a task on a thread, or under a lock, that its close waits for. So the close of a master never calls
// it from inside such a completion, whatever the master was doing when the close began.
public sealed class ReturnPlaceTests
{
    private const int Masters = 40;

    [Theory]
    [InlineData(ReturnPlaceEnum.OwnThread, 1)]
    [InlineData(ReturnPlaceEnum.OwnThread, 2)]
    [InlineData(ReturnPlaceEnum.UnderItsLock, 1)]
    [InlineData(ReturnPlaceEnum.UnderItsLock, 2)]
    public async Task Masters_that_close_at_any_moment_make_no_call_from_inside_the_completion_of_another(ReturnPlaceEnum place, int seed)
    {
        var random = new Random(seed);
        var store = new ControlledProvider();
        var written = 0L;
        for (var opened = 0; opened < Masters; opened++)
        {
            var provider = new ReturningProvider(store, place, (seed * 1000) + opened);
            await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Schema = PieceSchema.Schema,
                PersistenceProvider = provider,
                LeadershipCheckInterval = TimeSpan.FromMilliseconds(10),
                CheckpointAge = TimeSpan.FromMilliseconds(5),
            }, new EngineTestInputs { CheckpointBatchRoots = 1 });
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            Assert.Equal(written, master.Set<PieceSchema.Piece>().Enumerate().Count());
            for (var writes = random.Next(8); writes > 0; writes--)
            {
                await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(++written, 4)).AsTask().WaitAsync(Bound);
                if (random.Next(3) == 0)
                {
                    await Task.Delay(random.Next(12));
                }
            }

            Assert.Null(await Eventually.EndsAsync(master.CloseAsync().AsTask()));
            Assert.True(provider.Stuck.Length == 0, $"Master {opened}: {string.Join("\n\n", provider.Stuck)}");
        }
    }
}
