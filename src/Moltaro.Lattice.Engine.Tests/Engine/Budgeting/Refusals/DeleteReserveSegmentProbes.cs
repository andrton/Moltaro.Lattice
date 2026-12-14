using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// Probes of the reserve for one delete in an arena whose segments the budget bounds, not a native capacity: the
// nodes of a delete that find no free slot of their size and no free region take the blocks held for one
// delete, and what the structures hold stays within the limit (docs/design/write-path.md, "The refusal";
// docs/design/storage-and-maintenance.md, "The reserve for one delete"). The arena has segments of one region,
// 64 KiB, none kept in reserve. Wide is an entity type with the given number of Int64 fields, each in an index
// of its own, all of nodes of 1 KiB; Filler (FullArena.FillerType) fills the class of 1 KiB with its texts.
// The bytes part of the reserve grows with the indexes: with eight it is larger than one segment with its
// metadata.
public sealed class DeleteReserveSegmentProbes
{
    private const int Region = Arena.MaxBlockSize;

    private const long Limit = 4L * 1024 * 1024;

    [Theory]
    [InlineData(3)]
    [InlineData(8)]
    public async Task Delete_whose_nodes_find_no_free_slot_or_region_takes_held_blocks_and_no_segment_and_leaves_the_charge_within_the_limit(int indexes)
    {
        var schema = WideSchema(indexes);
        var allocator = new CountingNativeAllocator();
        await using var database = await OpenAsync(schema, allocator);
        var wide = database.Set("Wide");

        for (var id = 1L; id <= 3; id++)
        {
            await wide.InsertAsync(WideOf(wide, id, indexes)).AsTask().WaitAsync(Bound);
        }

        await FillTheClassOfTheNodesAsync(database);
        database.DrainRetired();
        using var holder = LeaveAbout(database, UnitEstimate(1) - 8, out var left);
        var segments = database.Counters.Arena.Segments;
        var part = DeleteReserve.Part(schema);
        database.ResetBudgetPeak();

        var deleted = await wide.DeleteAsync(1L).AsTask().WaitAsync(Bound);

        database.DrainRetired();
        var held = database.InspectHeld();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{indexes} indexes: part {part} B, a segment with its metadata {GrantBytes(Region) + SegmentMetadataBytes(Region)} B, free before {left} B; " +
            $"segments {segments} -> {database.Counters.Arena.Segments}; peak {held.Peak - Limit:+#;-#;0} B and charge at rest {held.Charged - Limit:+#;-#;0} B against the limit; " +
            $"held blocks {string.Join(", ", database.HeldNodeBlocks())}.");

        Assert.True(deleted.Changed);
        Assert.Null(wide.Get(1L));
        Assert.InRange(held.Peak, held.Charged, Limit + part);
        Assert.Equal(segments, database.Counters.Arena.Segments);
        Assert.True(held.Charged <= Limit, $"At rest after the delete the charge is {held.Charged - Limit} B above the limit.");
        OwnershipAudit.Expect(database);
    }

    // The free room is the grant of a segment and the estimate of a delete, less the bytes part of the reserve,
    // and beyond bytes more: ordinary admission takes the estimate and refuses the segment, and the part lent to
    // the delete would hold the segment beside it. The part counts no segment, so the nodes of the delete take
    // held blocks, before any region or segment, and the budget lends nothing to a segment. Wide has four
    // indexes, and Ranked of FullArena.Schema three; each holds two entities, so that the delete copies a leaf
    // in each index.
    [Theory]
    [InlineData("Wide", 8)]
    [InlineData("Wide", 100)]
    [InlineData("Wide", 3_000)]
    [InlineData("Ranked", 8)]
    [InlineData("Ranked", 400)]
    [InlineData("Ranked", 2_000)]
    public async Task Delete_whose_nodes_find_no_free_slot_or_region_takes_held_blocks_and_no_segment_also_where_the_lent_part_would_hold_one(string entityType, int beyond)
    {
        var schema = entityType == "Wide" ? WideSchema(4) : FullArena.Schema;
        var allocator = new CountingNativeAllocator();
        await using var database = await OpenAsync(schema, allocator);

        if (entityType == "Wide")
        {
            var wide = database.Set("Wide");
            await wide.InsertAsync(WideOf(wide, 1L, 4)).AsTask().WaitAsync(Bound);
            await wide.InsertAsync(WideOf(wide, 2L, 4)).AsTask().WaitAsync(Bound);
        }
        else
        {
            var ranked = database.Set<IndexSchema.Ranked>();
            await ranked.InsertAsync(FullArena.First).AsTask().WaitAsync(Bound);
            await ranked.InsertAsync(FullArena.Second).AsTask().WaitAsync(Bound);
        }

        await FillTheClassOfTheNodesAsync(database);
        database.DrainRetired();
        var whole = database.HeldNodeBlocks();
        var part = DeleteReserve.Part(schema);
        using var holder = LeaveAbout(database, GrantBytes(Region) + UnitEstimate(1) - part + beyond, out var left);
        var segments = database.Counters.Arena.Segments;

        var deleted = await database.Set(entityType).DeleteAsync(1L).AsTask().WaitAsync(Bound);

        database.DrainRetired();
        var held = database.InspectHeld();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{entityType}: part {part} B, free before {left} B; segments {segments} -> {database.Counters.Arena.Segments}; " +
            $"charge at rest {held.Charged - Limit:+#;-#;0} B against the limit; held blocks {string.Join(", ", whole)} -> {string.Join(", ", database.HeldNodeBlocks())}.");

        Assert.Equal([(IndexSchema.NodeBytes, entityType == "Wide" ? 8 : 6)], whole);
        Assert.True(deleted.Changed);
        Assert.Null(database.Set(entityType).Get(1L));
        Assert.NotNull(database.Set(entityType).Get(2L));
        Assert.Equal(segments, database.Counters.Arena.Segments);
        Assert.True(held.Charged <= Limit, $"At rest after the delete the charge is {held.Charged - Limit} B above the limit.");
        Assert.Equal(whole, database.HeldNodeBlocks());
        OwnershipAudit.Expect(database);
    }

    // With seven indexes the bytes part, 70,912 B, holds the estimate of the delete and a segment with its
    // metadata, 66,496 B, with 1,088 B to spare. Wide holds 150 entities, so that each of its trees has two
    // levels and a delete reserves 1 + 7 x 3 places in the queue of what is retired. The queue has let its ring
    // go, as it does once it is empty after a peak of more than 64 looks' worth, here made by replaces of a
    // filler under a held read; the fill grows it to at most a few places, and the delete grows it by doubling
    // to 32, which charges more than the 1,088 B at its peak. The held blocks alone would serve the nodes.
    [Fact]
    public async Task Delete_of_an_entity_of_a_type_with_seven_indexes_whose_nodes_find_no_free_slot_or_region_commits()
    {
        const int indexes = 7;
        var schema = WideSchema(indexes);
        await using var database = await OpenAsync(schema, new CountingNativeAllocator());
        var wide = database.Set("Wide");

        for (var id = 1L; id <= 150; id++)
        {
            await wide.InsertAsync(WideOf(wide, id, indexes)).AsTask().WaitAsync(Bound);
        }

        Assert.Equal(2, database.IndexNodes(wide.EntityType, "ByValue0").Select(node => node.Level).Distinct().Count());
        await LetTheRingOfTheRetiredQueueGoAsync(database);
        await FillTheClassOfTheNodesAsync(database);
        database.DrainRetired();
        Assert.InRange(RetiredPlaces(database), 0, 8);
        using var holder = LeaveAbout(database, 0, out var left);
        var segments = database.Counters.Arena.Segments;
        var places = RetiredPlaces(database);
        database.ResetBudgetPeak();

        var refusal = await Record.ExceptionAsync(() => wide.DeleteAsync(1L).AsTask().WaitAsync(Bound));

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{indexes} indexes: part {DeleteReserve.Part(schema)} B, free before {left} B, segments {segments} -> {database.Counters.Arena.Segments}, " +
            $"places of the queue {places}, peak {database.InspectHeld().Peak - Limit:+#;-#;0} B against the limit, held blocks {string.Join(", ", database.HeldNodeBlocks())}; " +
            $"the delete {(refusal is null ? "committed" : "ended with " + refusal.Message)}.");

        Assert.Null(refusal);
        Assert.Null(wide.Get(1L));
    }

    // An arena alone, of segments of one region, whose budget is at its limit with three segments: the table of
    // segments has four places, the first unused, so a fourth segment doubles it. With the reserve for one delete
    // open, its part would hold the room the growth makes first in the store of the arrays released after the
    // reads, but not the larger table: the budget lends nothing to the growth, and the refused allocation leaves
    // the charge and the store as they were.
    [Fact]
    public void Growth_of_the_segment_table_with_the_reserve_for_one_delete_open_takes_no_lent_byte_and_is_refused_at_the_limit()
    {
        const long part = 32_320;
        var owner = new RootHandle(1, 1);
        var budget = new MemoryBudget();
        budget.ReserveHeadroom(part, part);
        using var arena = new Arena(new ArenaOptions { SegmentSize = Region, MemoryLimit = 16L * Region, ReservedSegments = 0 }, budget);

        for (var segment = 0; segment < 3; segment++)
        {
            Assert.True(arena.TryAllocatePrepared(Region - 32, BlockKindEnum.Value, owner, out _));
        }

        Assert.Equal(3, arena.Counters.Segments);
        budget.Open(budget.Charged);
        var charged = budget.Charged;
        budget.OpenReserve();

        try
        {
            Assert.False(arena.TryAllocatePrepared(Region - 32, BlockKindEnum.Value, owner, out _));
        }
        finally
        {
            budget.CloseReserve();
        }

        Assert.Equal(charged, budget.Charged);
        Assert.Equal((0, 0), budget.AfterReadsRoom);
        Assert.Equal(3, arena.Counters.Segments);
    }

    // Wide with the indexes given, and Filler.
    private static LatticeSchema WideSchema(int indexes) => LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Wide",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }{{string.Concat(Enumerable.Range(0, indexes).Select(field => $$""", { "Id": {{field + 2}}, "Name": "Value{{field}}", "Type": "Int64" }"""))}} ],
              "PrimaryKey": [1],
              "Indexes": [ {{string.Join(", ", Enumerable.Range(0, indexes).Select(field => $$"""{ "Id": {{field + 1}}, "Name": "ByValue{{field}}", "Fields": [{{field + 2}}] }"""))}} ]
            },
            {{FullArena.FillerType}}
          ]
        }
        """);

    private static LatticeRecord WideOf(ILatticeSet set, long id, int indexes)
    {
        var record = new LatticeRecord(set.EntityType) { ["Id"] = id };

        for (var field = 0; field < indexes; field++)
        {
            record[$"Value{field}"] = id;
        }

        return record;
    }

    private static async Task<EngineDatabase> OpenAsync(LatticeSchema schema, CountingNativeAllocator allocator) =>
        await EngineMaster.OpenAsync(schema, new EngineTestInputs
        {
            Arena = new ArenaOptions { SegmentSize = Region, MemoryLimit = Limit, ReservedSegments = 0 },
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
        });

    // Writes fillers until the class of 1 KiB has no free slot, then, with room for the estimate of a write and
    // not for a segment, until the arena refuses one, so that the pools of the indexes, given back before that
    // refusal, hold nothing and the class has no free slot and the arena no free region.
    private static async Task FillTheClassOfTheNodesAsync(EngineDatabase database)
    {
        var fillers = database.Set("Filler");
        var id = 1L;

        while (HasFreeSlotOfANode(database))
        {
            await fillers.InsertAsync(FillerOf(fillers, id++)).AsTask().WaitAsync(Bound);
        }

        // A filler may start another receipt page. Leave room for both
        // that page and its write estimate, still less than one region.
        using (LeaveAbout(database, Region / 2, out _))
        {
            while (true)
            {
                var refusal = await Record.ExceptionAsync(() => fillers.InsertAsync(FillerOf(fillers, id++)).AsTask().WaitAsync(Bound));

                if (refusal is not null)
                {
                    Assert.Equal(LatticeErrorEnum.WriteRejected, Assert.IsType<LatticeException>(refusal).Error);
                    break;
                }
            }
        }

        // The premise.
        Assert.False(HasFreeSlotOfANode(database), "The class of 1 KiB has a free slot after the fill.");
        Assert.Equal(0, database.Counters.Arena.FreeRegions);
        Assert.Equal(0, database.ReservedNodeBytes());
    }

    // Replaces a filler with the same Tag, which retires its root alone, more times than 64 looks' worth while a
    // read is held, so that the ring of the queue of what is retired grows beyond them; once the read has left,
    // the drain empties the queue and lets its ring go (Engine.Protection.RetiredMemory).
    private static async Task LetTheRingOfTheRetiredQueueGoAsync(EngineDatabase database)
    {
        var fillers = database.Set("Filler");
        var record = new LatticeRecord(fillers.EntityType) { ["Id"] = 0L, ["Tag"] = "kept" };
        await fillers.InsertAsync(record).AsTask().WaitAsync(Bound);

        using (var read = await HeldRead.StartAsync(database, () => fillers.Get(0L)?.Get<long>("Id")))
        {
            await Task.Run(async () =>
            {
                for (var replace = 0; replace <= 64 * database.Epochs.SlotCount; replace++)
                {
                    await fillers.ReplaceAsync(record);
                }
            }).WaitAsync(Bound);

            await read.ReleaseAsync();
        }

        database.DrainRetired();

        // The premise.
        Assert.Equal(0, RetiredPlaces(database));
    }

    // The places of the ring of the queue of what is retired, as the queue reports its array.
    private static int RetiredPlaces(EngineDatabase database) =>
        database.InspectHeld().Arrays.Where(array => array.Owner == "RetiredQueue").Select(array => array.Length).DefaultIfEmpty(0).Max();

    // Read with no write in flight and no maintenance, so nothing changes it meanwhile.
    private static bool HasFreeSlotOfANode(EngineDatabase database) =>
        database.Parts!.Arena.RegionsWithFreeSlot[SizeClasses.IndexFor(IndexSchema.NodeBytes - BlockHeader.Size)] != 0;

    private static LatticeRecord FillerOf(ILatticeSet fillers, long id) =>
        new(fillers.EntityType) { ["Id"] = id, ["Tag"] = $"{id:D6}".PadRight(FullArena.TagLength, 't') };
}
