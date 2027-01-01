using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using Moltaro.Lattice.TestSupport.Lanes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Nodes;

// A child that loaded, a child that followed and a master that recovered answer as the model of the same entities does, and
// hold its entries, although two nodes may keep the members of one Set or Map in another order.
// LATTICE_MEMBER_SEEDS and LATTICE_MEMBER_FIRST_SEED size a long run.
public sealed class MembersOverNodesTests
{
    private const int Shelves = 60;

    private const int Searches = 30;

    private static readonly int Seeds = LongRun.Number("LATTICE_MEMBER_SEEDS", 1);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_MEMBER_FIRST_SEED", 1);

    [Theory(Skip = SkipReason.MemberIndexes)]
    [InlineData("Int64")]
    [InlineData("Folded")]
    [InlineData("Region")]
    public async Task Child_that_loaded_and_child_that_followed_find_what_their_master_does_at_one_position_of_all(string type)
    {
        foreach (var seed in Enumerable.Range(FirstSeed, Seeds))
        {
            var data = new ShelfData(ShelfAccess.Of(type), seed, Shelves);
            await using var master = await ReplicationNodes.OpenMasterAsync(data.Schema);
            await using var following = await ReplicationNodes.OpenChildAsync(master.ListenUri!);

            // The one child has followed every write, and the other loads what they left.
            await ShelfWrites.InsertAsync(master, data);
            await ShelfWrites.ChangeAsync(master, data, Shelves);
            await using var loaded = await ReplicationNodes.OpenChildAsync(master.ListenUri!);

            foreach (var round in new[] { "before", "after" })
            {
                foreach (var (node, name) in new[] { (master, "master"), (following, "child that followed"), (loaded, "child that loaded") })
                {
                    await node.WaitForPositionAsync(master.Position, Bound);
                    Expect(node, $"{name} {round} more writes", data);
                }

                await ShelfWrites.ChangeAsync(master, data, Shelves);
            }
        }
    }

    [Theory(Skip = SkipReason.MemberIndexes)]
    [InlineData("Int64", true)]
    [InlineData("Int64", false)]
    [InlineData("Exact", true)]
    [InlineData("Region", false)]
    public async Task Recovered_master_finds_what_the_last_write_left(string type, bool fromTheJournal)
    {
        foreach (var seed in Enumerable.Range(FirstSeed, Seeds))
        {
            var data = new ShelfData(ShelfAccess.Of(type), seed + 1, Shelves);
            var provider = new ControlledProvider();

            await using (var master = await OpenAsync(first: true))
            {
                await ShelfWrites.InsertAsync(master, data);
                await ShelfWrites.ChangeAsync(master, data, Shelves);
            }

            await using var recovered = await OpenAsync(first: false);
            Expect(recovered, "recovered master", data);

            await ShelfWrites.ChangeAsync(recovered, data, Shelves);
            Expect(recovered, "recovered master after changes", data);

            async Task<EngineDatabase> OpenAsync(bool first)
            {
                if (fromTheJournal)
                {
                    return await provider.OpenJournalOnlyAsync(first ? data.Schema : null);
                }

                var opened = EngineDatabase.Create(provider.Options(first ? data.Schema : null), new EngineTestInputs());
                await opened.OpenAsync().AsTask().WaitAsync(Bound);

                return opened;
            }
        }
    }

    private static void Expect(EngineDatabase node, string name, ShelfData data)
    {
        MemberEntries.Expect(node, name, data);
        OwnershipAudit.Expect(node);

        for (var search = 0; search < Searches; search++)
        {
            ShelfAnswer.Expect(node, data.On(name), data.Access, data.Shelves, data.NextSearch(), data.Random);

            var (searched, conditions) = data.NextWithConditions();
            ShelfAnswer.Expect(node, data.On(name), data.Access, data.Shelves, searched, data.Random, conditions);
        }
    }
}
