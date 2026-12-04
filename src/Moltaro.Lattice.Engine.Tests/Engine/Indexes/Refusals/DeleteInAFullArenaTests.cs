using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.Storage.Ordered;
using Moltaro.Lattice.Storage.Roots;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Refusals;

// A single delete is never refused for memory (docs/decisions/write-admission.md, "Master writes under memory
// pressure"), also where its indexes need nodes and the arena has no free slot of their size and no free
// region: a master holds blocks of the size of the nodes of its indexes, two for each index of the entity
// type with the most indexes of that size (DeleteReserve). Only a single delete takes them, in one more try
// after the last ordinary try of its resolution, and they are whole again from the blocks freed once what
// the delete retired is released. In an arena full but for the room of a root and its texts, whose fill ends
// by a refusal of a filler and leaves no free slot of the class of the nodes (FullArena):
// - The open takes nothing for the blocks: no native memory, and a charge of the headroom and the arrays of the
//   structures alone. The first index node of their size brings them, before any block of that size was
//   freed; in the arena the writes then filled, a delete of the first entity of Ranked commits.
// - A block of their size freed before the first index node of that size is freed, not held: the first node
//   brings them all still.
// - Once a delete that took them is published, its pools hold no node and the blocks are whole again, while a
//   read still holds what the delete retired.
// - A delete of the first entity of Ranked commits. Once what it retired is released and fillers have taken
//   every free slot again, a delete of the second entity of Ranked commits too, and every block of the arena
//   belongs to what the database holds (OwnershipAudit).
// - An index over four Strings, whose widest entries need nodes of 1,280 bytes, has held blocks of that size:
//   a delete of an entity of Quad commits in an arena filled with texts that take blocks of 1,280 bytes.
// - Closed after a delete that took the reserve, the database leaves its budget at zero and has returned
//   every native block it obtained (CountingNativeAllocator).
public sealed class DeleteInAFullArenaTests
{
    // The length of the Tag of a filler whose text entry takes a block of 1,280 bytes, the size of a node of
    // ByAll.
    private const int WideTagLength = 1_200;

    // Quad: the key Id and four Strings, A, B, C and D, with the index ByAll over the four; and Filler.
    private static readonly LatticeSchema Quads = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Quad",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "A", "Type": "String" },
                { "Id": 3, "Name": "B", "Type": "String" },
                { "Id": 4, "Name": "C", "Type": "String" },
                { "Id": 5, "Name": "D", "Type": "String" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByAll", "Fields": [2, 3, 4, 5] } ]
            },
            {{FullArena.FillerType}}
          ]
        }
        """);

    [Fact]
    public async Task Master_holds_no_block_for_one_delete_at_its_open_and_holds_them_from_its_first_index_node_so_that_a_delete_commits_in_the_arena_its_writes_filled()
    {
        var allocator = new CountingNativeAllocator();
        await using var database = await FullArena.OpenEmptyAsync(FullArena.Schema, allocator);

        // The open takes nothing for the blocks.
        Assert.Equal([(IndexSchema.NodeBytes, 0)], database.HeldNodeBlocks());
        Assert.Equal(0, allocator.OutstandingBytes);
        HeldInventory.ExpectAtRest(database, allocator);

        // The first index node of their size brings them, two for each of the three indexes of Ranked, before any
        // block of that size was freed.
        await database.Set<IndexSchema.Ranked>().InsertAsync(FullArena.First).AsTask().WaitAsync(Bound);

        Assert.Equal([(IndexSchema.NodeBytes, 6)], database.HeldNodeBlocks());

        Assert.True(await FullArena.FillUntilRefusedAsync(database, 1, FullArena.TagLength) > 0, "No text of 1 KiB fitted the arena.");
        FullArena.ExpectFull(database);

        await database.Set<IndexSchema.Ranked>().DeleteAsync(FullArena.First.Id).AsTask().WaitAsync(Bound);

        Assert.Null(database.Set<IndexSchema.Ranked>().Get(FullArena.First.Id));
        RankedSearch.ExpectFound(database, FullArena.First, []);
        OwnershipAudit.Expect(database);
    }

    [Fact]
    public async Task Block_of_the_size_of_the_nodes_freed_before_the_first_index_node_of_that_size_is_freed_and_not_held()
    {
        await using var database = await FullArena.OpenEmptyAsync(FullArena.Schema, new CountingNativeAllocator());

        // The text entry of a filler takes a block of the size of a node; the filler deleted and drained frees it.
        await FullArena.InsertFillersAsync(database, 1);
        await FullArena.FreeAsync(database, 1, 1);

        Assert.Equal([(IndexSchema.NodeBytes, 0)], database.HeldNodeBlocks());
        Assert.Equal(0, database.Counters.Arena.HeldBytes);

        await database.Set<IndexSchema.Ranked>().InsertAsync(FullArena.First).AsTask().WaitAsync(Bound);

        Assert.Equal([(IndexSchema.NodeBytes, 6)], database.HeldNodeBlocks());
        OwnershipAudit.Expect(database);
    }

    // The delete of the only entity of Ranked empties its trees and uses no node of what its pools took from the
    // held blocks.
    [Fact]
    public async Task Delete_that_took_the_held_blocks_leaves_its_pools_empty_and_the_held_blocks_whole_once_published_while_a_read_holds_what_it_retired()
    {
        await using var database = await FullArena.OpenEmptyAsync(FullArena.Schema, new CountingNativeAllocator());
        var ranked = database.Set<IndexSchema.Ranked>();
        await FullArena.FillAsync(database);
        FullArena.ExpectFull(database);
        Assert.Equal(0, database.ReservedNodeBytes());

        using var read = await HeldRead.StartAsync(database, () => ranked.Get(FullArena.First.Id)?.Id);

        var deleted = await Task.Run(() => ranked.DeleteAsync(FullArena.First.Id).AsTask()).WaitAsync(Bound);

        Assert.True(deleted.Changed);
        Assert.True(database.Counters.Arena.RetiredBytes > 0, "What the delete retired was released while a read held it.");
        Assert.Equal(0, database.ReservedNodeBytes());
        Assert.Equal([(IndexSchema.NodeBytes, 6)], database.HeldNodeBlocks());

        await read.ReleaseAsync();
        database.DrainRetired();

        OwnershipAudit.Expect(database);
    }

    [Fact]
    public async Task Delete_whose_index_nodes_find_no_free_slot_commits_and_once_what_it_retired_is_released_a_second_such_delete_commits()
    {
        await using var database = await FullArena.OpenEmptyAsync(FullArena.Schema, new NativeAllocator());
        var ranked = database.Set<IndexSchema.Ranked>();
        await ranked.InsertAsync(FullArena.Second);
        await FullArena.FillAsync(database);
        FullArena.ExpectFull(database);

        await ranked.DeleteAsync(FullArena.First.Id).AsTask().WaitAsync(Bound);

        Assert.Null(ranked.Get(FullArena.First.Id));
        RankedSearch.ExpectFound(database, FullArena.First, []);
        RankedSearch.ExpectFound(database, FullArena.Second, [FullArena.Second.Id]);

        // What the delete retired is released, and fillers take every slot that is free again.
        database.DrainRetired();
        await FullArena.FillUntilRefusedAsync(database, 1_000, FullArena.TagLength);
        FullArena.ExpectFull(database);

        await ranked.DeleteAsync(FullArena.Second.Id).AsTask().WaitAsync(Bound);

        Assert.Null(ranked.Get(FullArena.Second.Id));
        RankedSearch.ExpectFound(database, FullArena.Second, []);
        OwnershipAudit.Expect(database);
    }

    [Fact]
    public async Task Delete_whose_index_has_nodes_wider_than_1_KiB_commits_in_an_arena_full_of_blocks_of_that_size()
    {
        Assert.True(Quads.TryGetEntityType("Quad", out var quad));
        Assert.Equal(1_280, IndexLayout.Compile(quad.Indexes[0], RootLayout.Compile(quad, Quads)).NodeBytes);

        await using var database = await FullArena.OpenEmptyAsync(Quads, new NativeAllocator());
        var quads = database.Set("Quad");
        await quads.InsertAsync(QuadOf(quads, 1L, "a")).AsTask().WaitAsync(Bound);
        await quads.InsertAsync(QuadOf(quads, 2L, "b")).AsTask().WaitAsync(Bound);
        Assert.True(await FullArena.FillUntilRefusedAsync(database, 1, WideTagLength) > 0, "No text of 1,280 bytes fitted the arena.");
        FullArena.ExpectFull(database);

        await quads.DeleteAsync(1L).AsTask().WaitAsync(Bound);

        Assert.Null(quads.Get(1L));
        Assert.Empty(quads.Index("ByAll").Find(IndexKey.Equal("a", "a", "a", "a")));
        Assert.Equal([2L], quads.Index("ByAll").Find(IndexKey.Equal("b", "b", "b", "b")).Select(found => found.Get<long>("Id")));
        OwnershipAudit.Expect(database);
    }

    [Fact]
    public async Task Database_closed_after_a_delete_that_took_the_reserve_leaves_its_budget_at_zero_and_returns_every_native_block()
    {
        var allocator = new CountingNativeAllocator();
        var database = await FullArena.OpenEmptyAsync(FullArena.Schema, allocator);
        var budget = database.Budget;

        try
        {
            await FullArena.FillAsync(database);
            FullArena.ExpectFull(database);

            await database.Set<IndexSchema.Ranked>().DeleteAsync(FullArena.First.Id).AsTask().WaitAsync(Bound);
        }
        finally
        {
            await database.CloseAsync().AsTask().WaitAsync(Bound);
        }

        Assert.Equal(0, budget.Charged);
        allocator.ExpectEverythingReturned();
    }

    // An entity of Quad whose four Strings are the text given.
    private static LatticeRecord QuadOf(ILatticeSet quads, long id, string text) =>
        new(quads.EntityType) { ["Id"] = id, ["A"] = text, ["B"] = text, ["C"] = text, ["D"] = text };
}
