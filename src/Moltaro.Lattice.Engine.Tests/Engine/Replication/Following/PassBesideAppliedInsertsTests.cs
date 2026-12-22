using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.TestSupport.Enumeration;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// A child numbers the lifetimes it loads and applies in the order it takes them, so a pass on a child returns exactly
// the entities the child held at its start while it applies the inserts of a master that never pauses
// (docs/design/arena-protocol.md, "An enumeration"). After each step the child waits for the position of its master,
// so that what the master inserted meanwhile is applied before the next step.
public sealed class PassBesideAppliedInsertsTests
{
    private const ulong Seed = 0x9E3779B97F4A7C15;

    private const int Present = 100;

    // The first key the master inserts during the pass, above every key present, and the most it inserts: a writer
    // that would not stop does past them.
    private const long FirstInserted = 1_000_000;

    private const int MostInserts = 20 * Present;

    [Fact(Skip = InsertedAfterTheStart.Returned)]
    public async Task Pass_on_a_child_beside_a_master_that_inserts_without_pause_returns_exactly_the_entities_the_child_held_at_its_start()
    {
        var seed = new EngineTestInputs { IndexSeed = Seed };

        await using var master = await ReplicationNodes.OpenMasterAsync(IndexSchema.Utf8, seed);
        var inserts = master.Set<IndexSchema.Uncounted>();

        for (var id = 1L; id <= Present; id++)
        {
            await inserts.InsertAsync(new IndexSchema.Uncounted { Id = id, Number = 0 });
        }

        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, seed);
        await child.WaitForPositionAsync(master.Position);

        // The master starts to insert once the pass has taken its first step, and stops once the pass has ended or
        // stopped at its cap, or after its own most. Each step waits for one more insert than the steps before it,
        // so that the child applies at least one insert between two steps, and a pass that runs ahead of the master
        // still meets its inserts.
        var stop = false;
        Task? writer = null;
        using var written = new SemaphoreSlim(0);
        using var pass = child.Set<IndexSchema.Uncounted>().Enumerate().GetEnumerator();

        var taking = OwnThread.Run(() => PassSteps.Take(pass, Present + 1, _ =>
        {
            if (Volatile.Read(ref writer) is null)
            {
                Volatile.Write(ref writer, OwnThread.Run(() =>
                {
                    for (var id = FirstInserted; id < FirstInserted + MostInserts && !Volatile.Read(ref stop); id++)
                    {
                        OwnThread.Wait(inserts.InsertAsync(new IndexSchema.Uncounted { Id = id, Number = 0 }));
                        written.Release();
                    }
                }));
            }

            if (!written.Wait(Bound))
            {
                throw new TimeoutException("The master inserted nothing more within the bound of a wait.");
            }

            OwnThread.Wait(child.WaitForPositionAsync(master.Position));
        }));

        var failure = await Record.ExceptionAsync(() => taking.WaitAsync(Bound));

        Volatile.Write(ref stop, true);

        if (Volatile.Read(ref writer) is { } running)
        {
            await running.WaitAsync(Bound);
        }

        Assert.Null(failure);

        var (returned, ended) = await taking;
        var ids = returned.Select(entity => entity.Id).ToList();

        Assert.True(ended,
            $"The pass had not ended after {Present + 1} steps, one for each of the {Present} entities the child held at its start " +
            $"and one more: it returned {ids.Count(id => id <= Present)} of them and {ids.Count(id => id >= FirstInserted)} inserted after it began.");
        Assert.Equal(Enumerable.Range(1, Present).Select(id => (long)id), ids.Order());
    }
}
