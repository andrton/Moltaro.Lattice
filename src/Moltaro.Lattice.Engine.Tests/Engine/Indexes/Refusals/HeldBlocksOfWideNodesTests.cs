using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Refusals;

// The blocks held for one delete in a class of wide index nodes, of which a region holds one or two
// (docs/design/storage-and-maintenance.md, "The reserve for one delete"). The first index node of the class is
// allocated together with every block the class holds, taking regions as any allocation does, so that a delete
// commits in an arena its writes filled. When they cannot all be had, the allocation of that first node is
// refused as any allocation that does not fit: the write is refused for memory, and nothing is held.
//
// Broad is an entity type of the key Id and the given number of Strings, all in its one index ByAll: over 130
// its nodes are 64 KiB, one in a region, and over 70 they are 32 KiB, two in a region. The arena has segments
// of one region, 64 KiB, none kept in reserve, and a native capacity of the regions given; Filler
// (FullArena.FillerType) fills it with texts that take blocks of the size of the nodes.
public sealed class HeldBlocksOfWideNodesTests
{
    private const int Region = Arena.MaxBlockSize;

    [Theory]
    [InlineData(130, 65_536)]
    [InlineData(70, 32_768)]
    public async Task Delete_whose_index_has_nodes_of_which_a_region_holds_one_or_two_commits_in_the_arena_its_writes_filled(int strings, int nodeBytes)
    {
        var schema = BroadSchema(strings);
        Assert.Equal(nodeBytes, NodeBytes(schema));

        await using var database = await OpenAsync(schema, regions: 12);
        var broad = database.Set("Broad");
        await broad.InsertAsync(BroadOf(broad, 1L, "a", strings)).AsTask().WaitAsync(Bound);
        await broad.InsertAsync(BroadOf(broad, 2L, "b", strings)).AsTask().WaitAsync(Bound);

        Assert.Equal([(nodeBytes, 2)], database.HeldNodeBlocks());

        Assert.True(await FullArena.FillUntilRefusedAsync(database, 1, nodeBytes - 100) > 0, "No text of the size of a node fitted the arena.");
        Assert.Equal(0, database.Counters.Arena.FreeRegions);
        Assert.Equal(0, database.Parts!.Arena.RegionsWithFreeSlot[SizeClasses.IndexFor(nodeBytes - BlockHeader.Size)]);

        var deleted = await broad.DeleteAsync(1L).AsTask().WaitAsync(Bound);

        Assert.True(deleted.Changed);
        Assert.Null(broad.Get(1L));
        Assert.NotNull(broad.Get(2L));
        OwnershipAudit.Expect(database);
    }

    // With the regions given, the first entity of Broad, the first node of its index and the two blocks held for
    // one delete fit: a region for the root, and for the node and the blocks four regions of 64 KiB or two of
    // 32 KiB less the first. With one region less, the first node cannot be had together with its blocks.
    [Theory]
    [InlineData(130, 65_536, 4)]
    [InlineData(70, 32_768, 3)]
    public async Task First_node_of_a_wide_class_that_cannot_be_had_together_with_its_held_blocks_is_refused_for_memory_and_leaves_nothing_held(int strings, int nodeBytes, int regions)
    {
        var schema = BroadSchema(strings);

        // The premise: with the regions given, the insert commits and the class holds its two blocks.
        await using (var fits = await OpenAsync(schema, regions))
        {
            var set = fits.Set("Broad");
            await set.InsertAsync(BroadOf(set, 1L, "a", strings)).AsTask().WaitAsync(Bound);

            Assert.Equal([(nodeBytes, 2)], fits.HeldNodeBlocks());
        }

        await using var database = await OpenAsync(schema, regions - 1);
        var broad = database.Set("Broad");

        await FullArena.ExpectRefusedAsync(broad.InsertAsync(BroadOf(broad, 1L, "a", strings)).AsTask());

        Assert.Null(broad.Get(1L));
        Assert.Equal([(nodeBytes, 0)], database.HeldNodeBlocks());
        Assert.Equal(0, database.Counters.Arena.HeldBytes);
        OwnershipAudit.Expect(database);
    }

    // Broad with the given number of Strings, and Filler.
    private static LatticeSchema BroadSchema(int strings) => LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Broad",
              "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }{{string.Concat(Enumerable.Range(0, strings).Select(field => $$""", { "Id": {{field + 2}}, "Name": "S{{field}}", "Type": "String" }"""))}} ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByAll", "Fields": [{{string.Join(", ", Enumerable.Range(0, strings).Select(field => field + 2))}}] } ]
            },
            {{FullArena.FillerType}}
          ]
        }
        """);

    // The bytes of a node of ByAll.
    private static int NodeBytes(LatticeSchema schema)
    {
        Assert.True(schema.TryGetEntityType("Broad", out var broad));

        return IndexLayout.Compile(broad.Indexes[0], RootLayout.Compile(broad, schema)).NodeBytes;
    }

    private static Task<EngineDatabase> OpenAsync(LatticeSchema schema, int regions) =>
        EngineMaster.OpenAsync(schema, new EngineTestInputs
        {
            Arena = new ArenaOptions
            {
                SegmentSize = Region,
                MemoryLimit = 32L * 1024 * 1024,
                NativeCapacityLimit = regions * (long)Region,
                ReservedSegments = 0,
            },
            Allocator = new CountingNativeAllocator(),
            DisableBackgroundMaintenance = true,
        });

    // An entity of Broad whose Strings are all the text given.
    private static LatticeRecord BroadOf(ILatticeSet set, long id, string text, int strings)
    {
        var record = new LatticeRecord(set.EntityType) { ["Id"] = id };

        for (var field = 0; field < strings; field++)
        {
            record[$"S{field}"] = text;
        }

        return record;
    }
}
