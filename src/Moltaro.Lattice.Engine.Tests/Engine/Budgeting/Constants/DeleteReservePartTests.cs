using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Measurements;
using Moltaro.Lattice.Measurements.Scenarios.StorageChurn;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Allocation;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Constants;

// The bytes part of the reserve for one delete (DeleteReserve) is computed from the schema and held in the
// headroom of a master, beside its measured parts and the slots of the protection of reads (HeadroomParts,
// Headroom.ReadSlotArrayBytes). A child admits no write and holds no part: beside ChildBytes and the measured
// parts it holds the reserve for one delete it forwards, the estimate of one write and one frame of its request,
// 69,244 bytes (Headroom.ChildDeleteReserveBytes). The figures:
// - The reference fixture: User has three secondary indexes, 1 + 3 x 67 = 202 places; the estimate of a
//   delete, 3,712 bytes, a ring of 402 places, 19,320 bytes, and one of 201, 9,672 bytes: 32,704 bytes.
// - TreeSchema, without a secondary index: one place; 3,712 bytes and a ring of 4 places, 216 bytes: 3,928
//   bytes.
// The node blocks of the reserve: two for each index of the entity type with the most indexes of a node size.
// Every index of the fixture has nodes of 1 KiB, and User has the most, three: a master holds six blocks of
// 1 KiB once its writes have freed that many, which the audit of the ownership of blocks counts.
// The worst take measured is that of a delete of a User whose indexes find no free slot of the size of their
// nodes, in an arena filled to the end (FullArena), once the queue of what is retired holds nothing: the most
// the budget charged during the delete beyond what it held before, which the test reports, is within the part.
// The schema of that test is the fixture with Filler beside its entity types; a type without a secondary
// index leaves the part of the fixture as it is.
public sealed class DeleteReservePartTests
{
    private const long Limit = 64L * Segment;

    // Users written before the held blocks are counted: each after the first replaces a leaf of each of the
    // three indexes of User, so that their writes free more than six nodes once drained.
    private const int HeldBlocksUsers = 8;

    private static readonly LatticeSchema Fixture = LatticeSchema.Compile(ReferenceFixture.SchemaJson);

    private static readonly LatticeSchema FixtureWithFillers = LatticeSchema.Compile(
        ReferenceFixture.SchemaJson.Replace("\"EntityTypes\": [", "\"EntityTypes\": [ " + FullArena.FillerType + ",", StringComparison.Ordinal));

    [Theory]
    [InlineData(nameof(ReferenceFixture), 32_704)]
    [InlineData(nameof(TreeSchema), 3_928)]
    public async Task Headroom_of_a_master_holds_the_part_for_one_delete_that_its_schema_gives(string schemaName, long part)
    {
        var schema = schemaName == nameof(TreeSchema) ? TreeSchema.Schema : Fixture;
        await using var master = await OpenAsync(Limit, new CountingNativeAllocator(), schema: schema);

        Assert.Equal(part, DeleteReserve.Part(schema));
        Assert.Equal(HeadroomParts(schema, LatticeRoleEnum.Master) + Headroom.ReadSlotArrayBytes(), master.InspectHeld().Headroom);
    }

    [Fact]
    public async Task Headroom_of_a_child_holds_no_part_for_one_delete_but_the_reserve_for_one_delete_it_forwards()
    {
        await using var master = await OpenAsync(Limit, new CountingNativeAllocator(), listen: true, schema: Fixture);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, Limit),
            new EngineTestInputs { Allocator = new CountingNativeAllocator(), DisableBackgroundMaintenance = true });

        Assert.Equal(HeadroomParts(Fixture, LatticeRoleEnum.Child) + Headroom.ChildDeleteReserveBytes + Headroom.ReadSlotArrayBytes(),
            child.InspectHeld().Headroom);
    }

    [Fact]
    public async Task Master_of_the_reference_fixture_holds_six_blocks_of_1_KiB_for_the_index_nodes_of_one_delete()
    {
        await using var master = await OpenAsync(Limit, new CountingNativeAllocator(), schema: Fixture);
        var users = master.Set("User");

        for (var id = 1L; id <= HeldBlocksUsers; id++)
        {
            await users.InsertAsync(ChurnTrace.User(users.EntityType, id, version: 0, size: 16, region: "north")).AsTask().WaitAsync(Bound);
        }

        master.DrainRetired();

        Assert.Equal<(int, int)>([(1_024, 6)], master.HeldNodeBlocks());
        OwnershipAudit.Expect(master);
    }

    [Fact]
    public async Task Delete_of_a_user_whose_index_nodes_find_no_free_slot_takes_no_more_than_the_part_for_one_delete()
    {
        Assert.Equal(DeleteReserve.Part(Fixture), DeleteReserve.Part(FixtureWithFillers));

        await using var database = await FullArena.OpenEmptyAsync(FixtureWithFillers, new NativeAllocator());
        var users = database.Set("User");
        await users.InsertAsync(ChurnTrace.User(users.EntityType, 1L, version: 0, size: 16, region: "north")).AsTask().WaitAsync(Bound);
        Assert.True(await FullArena.FillUntilRefusedAsync(database, 1, FullArena.TagLength) > 0, "No text of 1 KiB fitted the arena.");
        FullArena.ExpectFull(database);
        database.DrainRetired();
        database.ResetBudgetPeak();
        var before = database.InspectHeld().Charged;

        Assert.True((await users.DeleteAsync(1L).AsTask().WaitAsync(Bound)).Changed);

        var take = database.InspectHeld().Peak - before;

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"A delete of a User whose indexes found no free slot took {take} bytes; the part for one delete of the fixture is {DeleteReserve.Part(Fixture)}.");
        Assert.InRange(take, UnitEstimate(1), DeleteReserve.Part(Fixture));
    }
}
