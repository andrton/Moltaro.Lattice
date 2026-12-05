using Moltaro.Lattice.Engine.Tests.Engine.Ownership;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Splits;

// A load in the order of the identities leaves the leaves of every index full (docs/design/ordered-index.md,
// "Writes"): ByLogin takes its entries at the end of the last leaf, and ByRegionAndLogin as 16 interleaved
// runs, one in each region, each a run inside the tree but the last, which a split at the insert point
// leaves full where a split in the middle left them half full. 16,000 members, a thousand a region, so that
// the partial leaf at the end of each run weighs little. The fill of each index is at least 90%, and the
// arena holds the roots, the live nodes and the text table and nothing beside them (OwnershipAudit), so the
// retained data falls with the nodes the split saves.
public sealed class FullLeavesAfterLoadTests
{
    private const int Members = 16_000;

    [Fact(Skip = RunSplit.NotImplemented)]
    public async Task A_load_of_interleaved_runs_leaves_every_index_at_least_ninety_percent_full()
    {
        await using var database = await EngineMaster.OpenAsync(SplitSchema.Schema);

        await RunFixture.InsertMembersAsync(database, Members);
        database.DrainRetired();

        foreach (var index in new[] { "ByLogin", "ByRegionAndLogin" })
        {
            var fill = RunSplit.FillOf(database, "Member", index);

            TestContext.Current.TestOutputHelper?.WriteLine($"Member.{index}: {IndexContents.Of(database, "Member", index).Nodes} nodes, leaf fill {fill:P1}.");
            Assert.True(fill >= 0.9, $"Member.{index} has a leaf fill of {fill:P1} after the load.");
        }

        OwnershipAudit.Expect(database);
    }
}
