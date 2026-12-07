using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// A child builds and follows its indexes by the rule its master writes them by (docs/design/ordered-index.md,
// "Writes"): loaded from a master that holds the members and teams of FullLeavesAfterLoadTests and
// RunInsideTheTreeTests, it has the leaf fill a load gives, at least 90% in each index; following the master
// through the two passes of renames, Team.ByName on the child holds at most 10% more nodes than after its
// load at every report, and a search of it finds every team renamed so far under its new name.
public sealed class ChildOfARunSplitTests
{
    private const int Members = 16_000;

    private const int Teams = 3_000;

    // The open of the child loads the 19,000 roots into a primary index and three ordered indexes. It takes
    // 0.75 s at rest and up to 11 s in a suite run beside another suite; in a loaded suite, whose process the
    // garbage collector paused for most of the time, the inserts before it took 160 s against 0.9 s at rest,
    // and the open, which by the same slowdown needed 110 to 270 s, failed at the minute of TestWait.Bound. A
    // load whose frames stop arriving still fails by the open timeout of the child, and an open that hangs
    // fails after this bound.
    private static readonly TimeSpan LoadBound = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task A_child_has_full_leaves_after_its_load_and_keeps_them_while_it_follows_the_renames_of_its_master()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(SplitSchema.Schema);

        await RunFixture.InsertMembersAsync(master, Members);
        await RunFixture.InsertTeamsAsync(master, Teams);

        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(master.ListenUri!), new EngineTestInputs(), LoadBound);

        await child.WaitForPositionAsync(master.Position, Bound);

        foreach (var (entityType, index) in new[] { ("Member", "ByLogin"), ("Member", "ByRegionAndLogin"), ("Team", "ByName") })
        {
            var fill = RunSplit.FillOf(child, entityType, index);

            TestContext.Current.TestOutputHelper?.WriteLine($"{entityType}.{index} on the child: leaf fill {fill:P1} after its load.");
            Assert.True(fill >= 0.9, $"{entityType}.{index} on the child has a leaf fill of {fill:P1} after its load.");
        }

        var loaded = IndexContents.Of(child, "Team", "ByName").Nodes;
        var reports = new List<int>();

        foreach (var capitals in new[] { true, false })
        {
            for (var id = 1L; id <= Teams; id++)
            {
                await RunFixture.RenameTeamAsync(master, id, capitals);

                if (id % (Teams / 4) == 0)
                {
                    await child.WaitForPositionAsync(master.Position, Bound);

                    reports.Add(IndexContents.Of(child, "Team", "ByName").Nodes);
                    Assert.Equal(id, RunFixture.TeamOf(child, RunFixture.TeamName(id, capitals)));
                    Assert.Equal(1L, RunFixture.TeamOf(child, RunFixture.TeamName(1, capitals)));
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"Team.ByName on the child: {loaded} nodes after its load, then {string.Join(", ", reports)}.");

        Assert.Equal(8, reports.Count);
        Assert.All(reports, nodes => Assert.True(nodes * 10 <= loaded * 11, $"ByName on the child holds {nodes} nodes, more than a tenth above the {loaded} after its load."));
    }
}
