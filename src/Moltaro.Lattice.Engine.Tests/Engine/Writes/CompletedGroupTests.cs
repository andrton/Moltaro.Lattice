using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Writes;

[Collection<ForcedGarbageCollectionCollection>]
public sealed class CompletedGroupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true, Skip = PersistenceSkip.DurableCommit)]
    public async Task The_last_group_releases_its_prepared_write_before_close_without_another_submission(bool fail)
    {
        var prepared = new WeakReference(null);
        var storage = new HeldPersistence(inline: true) { WatchFirstWrite = prepared };
        await using var database = await EngineMaster.OpenAsync(PieceSchema.Schema, new EngineTestInputs { Persistence = storage });

        try
        {
            // Complete inline on the pool, away from the test dispatcher. Consume the ValueTask
            // there too, since its source owns the prepared record even after completion.
            var completed = Task.Run(() =>
            {
                var write = database.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 10));
                var commit = Assert.Single(storage.Commits);
                Assert.True(prepared.IsAlive);

                if (fail)
                {
                    commit.Fail(new IOException("Lost commit reply."));
                }
                else
                {
                    commit.Release();
                }

                return write.AsTask();
            });

            if (fail)
            {
                var error = await Assert.ThrowsAsync<LatticeException>(() => completed.WaitAsync(Bound));
                Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, error.Error);
            }
            else
            {
                Assert.True((await completed.WaitAsync(Bound)).Changed);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.False(prepared.IsAlive);
            GC.KeepAlive(database);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }
}
