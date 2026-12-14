using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Build;

// A child keeps no secondary index while it loads and catches up, and builds each one once before it is
// Ready, from the roots it holds then (docs/design/ordered-index.md, "A child", "The build after a load"):
// - for no entity, one, a leaf of ByNumber full and one more, and enough for trees of three levels, every
//   index of the child holds the entries of its master, which built them by inserts, in the shape of a
//   B+tree, its leaves full but the last, with no record of a run and no reserve taken;
// - the indexes it built take the inserts, the deletes and the changes of keys it follows as indexes built by
//   inserts do, and every block of its arena is owned (OwnershipAudit);
// - a child whose arena holds the roots of its master and not the nodes of their index fails its open with
//   Unavailable and holds nothing, while the same roots of a type with no index fit it (TwoRegionArena).
// A test waits for the child through the position of the master, within the bound of the tests
// (ReplicationNodes.ChildWaitingBeyondTheBound).
public sealed class ChildBuildTests
{
    [Theory(Skip = BuildSchema.NotBuiltInBulk)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(61)]
    [InlineData(62)]
    [InlineData(5_000)]
    public async Task Child_builds_every_index_from_the_roots_it_loaded_with_the_entries_of_its_master_in_full_leaves(int count)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(BuildSchema.Schema);

        await BuildSchema.InsertAsync(master, 1, count);

        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(master.ListenUri!), new EngineTestInputs());

        BuiltIndexes.ExpectSame(master, child);
        BuiltIndexes.ExpectBuilt(child);

        if (count == 5_000)
        {
            Assert.Equal(3, IndexContents.Of(child, "Counted", "ByNumber").Height);
        }
    }

    [Fact]
    public async Task Child_keeps_the_indexes_it_built_through_the_inserts_deletes_and_changes_of_keys_it_follows()
    {
        const int Count = 2_000;

        await using var master = await ReplicationNodes.OpenMasterAsync(BuildSchema.Schema);

        await BuildSchema.InsertAsync(master, 1, Count);

        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(master.ListenUri!), new EngineTestInputs());

        await BuildSchema.ChangeAsync(master, Count);
        await child.WaitForPositionAsync(master.Position).AsTask().WaitAsync(Bound);

        BuiltIndexes.ExpectSame(master, child);
        BuiltIndexes.ExpectShape(child);
        OwnershipAudit.Expect(child);
    }

    [Theory]
    [InlineData("Uncounted", true)]
    [InlineData("Counted", false)]
    public async Task Child_whose_arena_holds_the_roots_of_its_master_and_not_the_nodes_of_their_index_fails_its_open_and_holds_nothing(string entityType, bool opens)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(BuildSchema.Schema);

        await TwoRegionArena.InsertAsync(master, entityType);

        var allocator = new CountingNativeAllocator();
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound), new EngineTestInputs { Arena = TwoRegionArena.Options, Allocator = allocator });

        if (opens)
        {
            await child.OpenAsync().AsTask().WaitAsync(Bound);
            Assert.Equal(TwoRegionArena.Count, child.Set(entityType).Enumerate().Count());
            await child.CloseAsync();
            allocator.ExpectEverythingReturned();

            return;
        }

        var failure = await Assert.ThrowsAsync<LatticeException>(() => child.OpenAsync().AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        allocator.ExpectEverythingReturned();

        var set = master.Set(entityType);

        await NothingRegistered.ExpectAsync(master, async () => await set.UpsertAsync(TwoRegionArena.RecordOf(set, 1)));
    }
}
