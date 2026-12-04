using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Measurements;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Allocation;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Constants;

// The bytes part of the reserve for one delete (DeleteReserve) is computed from the schema and held in the
// headroom of a master, beside its measured parts and the slots of the protection of reads (HeadroomParts,
// Headroom.ReadSlotArrayBytes). A child admits no write and holds no part, only ChildBytes beside the
// measured parts. The figures:
// - The reference fixture: User has three secondary indexes, 1 + 3 x 67 = 202 places; the estimate of a
//   delete, 3,328 bytes, a ring of 402 places, 19,320 bytes, and one of 201, 9,672 bytes: 32,320 bytes.
// - TreeSchema, without a secondary index: one place; 3,328 bytes and a ring of 4 places, 216 bytes: 3,544
//   bytes.
// The worst take measured is that of a delete of a User whose indexes find no free slot of the size of their
// nodes, in an arena filled to the end (FullArena), once the queue of what is retired holds nothing: the most
// the budget charged during the delete beyond what it held before, which the test reports, is within the part.
// The schema of that test is the fixture with Filler beside its entity types; a type without a secondary
// index leaves the part of the fixture as it is.
public sealed class DeleteReservePartTests
{
    private const long Limit = 64L * Segment;

    private static readonly LatticeSchema Fixture = LatticeSchema.Compile(ReferenceFixture.SchemaJson);

    private static readonly LatticeSchema FixtureWithFillers = LatticeSchema.Compile(
        ReferenceFixture.SchemaJson.Replace("\"EntityTypes\": [", "\"EntityTypes\": [ " + FullArena.FillerType + ",", StringComparison.Ordinal));

    [Theory(Skip = DeleteReserve.NotImplemented)]
    [InlineData(nameof(ReferenceFixture), 32_320)]
    [InlineData(nameof(TreeSchema), 3_544)]
    public async Task Headroom_of_a_master_holds_the_part_for_one_delete_that_its_schema_gives(string schemaName, long part)
    {
        var schema = schemaName == nameof(TreeSchema) ? TreeSchema.Schema : Fixture;
        await using var master = await OpenAsync(Limit, new CountingNativeAllocator(), schema: schema);

        Assert.Equal(part, DeleteReserve.Part(schema));
        Assert.Equal(HeadroomParts(schema, LatticeRoleEnum.Master) + Headroom.ReadSlotArrayBytes(), master.InspectHeld().Headroom);
    }

    [Fact]
    public async Task Headroom_of_a_child_holds_no_part_for_one_delete()
    {
        await using var master = await OpenAsync(Limit, new CountingNativeAllocator(), listen: true, schema: Fixture);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, Limit),
            new EngineTestInputs { Allocator = new CountingNativeAllocator(), DisableBackgroundMaintenance = true });

        Assert.Equal(HeadroomParts(Fixture, LatticeRoleEnum.Child) + Headroom.ReadSlotArrayBytes(), child.InspectHeld().Headroom);
    }

    [Fact(Skip = DeleteReserve.NotImplemented)]
    public async Task Delete_of_a_user_whose_index_nodes_find_no_free_slot_takes_no_more_than_the_part_for_one_delete()
    {
        Assert.Equal(DeleteReserve.Part(Fixture), DeleteReserve.Part(FixtureWithFillers));

        await using var database = await FullArena.OpenEmptyAsync(FixtureWithFillers, new NativeAllocator());
        var users = database.Set("User");
        await users.InsertAsync(UserOf(users, 1L)).AsTask().WaitAsync(Bound);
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

    // A User of the fixture's form, with no group.
    private static LatticeRecord UserOf(ILatticeSet users, long id) => new(users.EntityType)
    {
        ["Id"] = id,
        ["Login"] = $"user{id:D8}",
        ["Email"] = $"user{id:D8}@example.org",
        ["DisplayName"] = $"User {id:D8}",
        ["Region"] = "north",
        ["IsActive"] = true,
        ["Groups"] = new List<long>(),
    };
}
