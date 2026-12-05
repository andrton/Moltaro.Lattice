namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// Renames as the write trace makes them keep an index within a tenth of its nodes after load
// (docs/design/ordered-index.md, "Writes"). The first pass renames every team, in the order of the
// identities, to its name in capitals, which sorts before every old name: the new names are a run inside the
// tree, in front of the old ones, which a split in the middle left in leaves half full and a split at the
// insert point leaves full, while the removes of the old names empty the leaves in front of which the run
// goes. The second pass renames them back, after every name in capitals: entries at the end of the last
// leaf. 3,000 teams, two passes reported eight times; ByName has at most 10% more nodes than after load at
// every report, and finds every team under its name.
public sealed class RunInsideTheTreeTests
{
    private const int Teams = 3_000;

    [Fact(Skip = RunSplit.NotImplemented)]
    public async Task Renames_to_names_that_sort_before_every_old_one_keep_the_index_within_a_tenth_of_its_nodes_after_load()
    {
        await using var database = await EngineMaster.OpenAsync(SplitSchema.Schema);

        await RunFixture.InsertTeamsAsync(database, Teams);

        var loaded = IndexContents.Of(database, "Team", "ByName").Nodes;
        var reports = new List<int>();

        foreach (var capitals in new[] { true, false })
        {
            for (var id = 1L; id <= Teams; id++)
            {
                await RunFixture.RenameTeamAsync(database, id, capitals);

                if (id % (Teams / 4) == 0)
                {
                    reports.Add(IndexContents.Of(database, "Team", "ByName").Nodes);
                    Assert.Equal(id, RunFixture.TeamOf(database, RunFixture.TeamName(id, capitals)));
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"Team.ByName: {loaded} nodes after load, then {string.Join(", ", reports)}.");

        Assert.Equal(8, reports.Count);
        Assert.All(reports, nodes => Assert.True(nodes * 10 <= loaded * 11, $"ByName holds {nodes} nodes, more than a tenth above the {loaded} after load."));
    }
}
