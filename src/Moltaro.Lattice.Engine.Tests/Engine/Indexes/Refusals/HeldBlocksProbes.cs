using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Refusals;

// Probes of the blocks a master holds for the index nodes of one delete (docs/design/storage-and-maintenance.md,
// "The reserve for one delete"): in an arena full but for the room of a root (FullArena), a single delete
// commits; the held blocks are whole again once the delete has completed and what it retired is freed after
// the reads, for every size class; a delete that finds them taken waits for the reads and commits after them;
// and an instance kept alive after its close holds none of it.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class HeldBlocksProbes
{
    // Mixed: the key Id, Number in ByNumber, whose nodes are 1 KiB, and four Strings in ByAll, whose nodes are
    // 1,280 bytes; and Filler.
    private static readonly LatticeSchema Mixed = LatticeSchema.Compile($$"""
        {
          "EntityTypes": [
            {
              "Id": 1, "Name": "Mixed",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Number", "Type": "Int64" },
                { "Id": 3, "Name": "A", "Type": "String" },
                { "Id": 4, "Name": "B", "Type": "String" },
                { "Id": 5, "Name": "C", "Type": "String" },
                { "Id": 6, "Name": "D", "Type": "String" }
              ],
              "PrimaryKey": [1],
              "Indexes": [ { "Id": 1, "Name": "ByNumber", "Fields": [2] }, { "Id": 2, "Name": "ByAll", "Fields": [3, 4, 5, 6] } ]
            },
            {{FullArena.FillerType}}
          ]
        }
        """);

    [Fact]
    public async Task Held_blocks_are_whole_again_once_a_delete_that_took_them_has_completed_and_what_it_retired_is_released()
    {
        await using var database = await FullArena.OpenEmptyAsync(FullArena.Schema, new CountingNativeAllocator());
        var ranked = database.Set<IndexSchema.Ranked>();
        await ranked.InsertAsync(FullArena.Second).AsTask().WaitAsync(Bound);
        await FullArena.FillAsync(database);
        FullArena.ExpectFull(database);

        await ranked.DeleteAsync(FullArena.First.Id).AsTask().WaitAsync(Bound);
        database.DrainRetired();

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Held after the delete and the drain: {string.Join(", ", database.HeldNodeBlocks())}; nodes in the pools {database.ReservedNodeBytes() / IndexSchema.NodeBytes}.");
        Assert.Equal([(IndexSchema.NodeBytes, 6)], database.HeldNodeBlocks());
        OwnershipAudit.Expect(database);
    }

    [Fact]
    public async Task Delete_whose_indexes_have_nodes_of_two_sizes_commits_in_a_full_arena_and_the_blocks_of_both_sizes_are_whole_again_after_the_reads()
    {
        var options = new ArenaOptions
        {
            SegmentSize = Arena.MaxBlockSize,
            MemoryLimit = 32L * 1024 * 1024,
            NativeCapacityLimit = 6L * Arena.MaxBlockSize,
            ReservedSegments = 0,
        };
        await using var database = await EngineMaster.OpenAsync(Mixed, new EngineTestInputs { Arena = options, Allocator = new CountingNativeAllocator(), DisableBackgroundMaintenance = true });
        var mixed = database.Set("Mixed");
        await mixed.InsertAsync(MixedOf(mixed, 1L, "a")).AsTask().WaitAsync(Bound);
        await mixed.InsertAsync(MixedOf(mixed, 2L, "b")).AsTask().WaitAsync(Bound);
        Assert.Equal([(1_024, 2), (1_280, 2)], database.HeldNodeBlocks());

        // Fillers of either size take every free slot of both classes, until neither fits.
        var id = 1L;
        while (true)
        {
            var afterWide = await FillAsync(database, id, 1_200);
            var afterNarrow = await FillAsync(database, afterWide, FullArena.TagLength);

            if (afterNarrow == id)
            {
                break;
            }

            id = afterNarrow;
        }

        Assert.Equal(0, database.Counters.Arena.FreeRegions);

        var deleted = await mixed.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        database.DrainRetired();

        TestContext.Current.TestOutputHelper?.WriteLine($"Held after the delete and the drain: {string.Join(", ", database.HeldNodeBlocks())}.");
        Assert.True(deleted.Changed);
        Assert.Null(mixed.Get(1L));
        Assert.Equal([2L], mixed.Index("ByAll").Find(IndexKey.Equal("b", "b", "b", "b")).Select(found => found.Get<long>("Id")));
        Assert.Equal([(1_024, 2), (1_280, 2)], database.HeldNodeBlocks());
        OwnershipAudit.Expect(database);
    }

    // Three entities of Ranked and a read held before the first delete, which takes the held blocks; the read
    // keeps what the first delete retired, so the second waits for it, honors its token, and once the read has
    // left a third delete commits, and so does the second key afterwards.
    [Fact]
    public async Task Delete_in_a_full_arena_after_one_took_the_held_blocks_waits_for_a_held_read_honors_its_token_and_a_delete_commits_once_the_read_has_left()
    {
        await using var database = await FullArena.OpenEmptyAsync(FullArena.Schema, new CountingNativeAllocator());
        var ranked = database.Set<IndexSchema.Ranked>();
        await ranked.InsertAsync(FullArena.Second).AsTask().WaitAsync(Bound);
        await ranked.InsertAsync(Third).AsTask().WaitAsync(Bound);
        await FullArena.FillAsync(database);
        FullArena.ExpectFull(database);
        database.DrainRetired();

        using var read = await HeldRead.StartAsync(database, () => ranked.Get(FullArena.First.Id)?.Id);

        // The first delete commits without waiting: nothing was retired before it.
        Assert.True((await Task.Run(() => ranked.DeleteAsync(FullArena.First.Id).AsTask()).WaitAsync(Bound)).Changed);
        Assert.True(database.Counters.Arena.RetiredBytes > 0, "What the first delete freed was released while a read held it.");

        using var cancellation = new CancellationTokenSource();
        var waits = RefusedWriteWait.Begins(database);
        var second = Task.Run(() => ranked.DeleteAsync(FullArena.Second.Id, cancellation.Token).AsTask());

        await RefusedWriteWait.ExpectWaitingAsync(waits, second);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Bound));
        Assert.NotNull(ranked.Get(FullArena.Second.Id));

        await read.ReleaseAsync();

        Assert.True((await ranked.DeleteAsync(Third.Id).AsTask().WaitAsync(Bound)).Changed);
        Assert.True((await ranked.DeleteAsync(FullArena.Second.Id).AsTask().WaitAsync(Bound)).Changed);
        Assert.Null(ranked.Get(FullArena.First.Id));
        Assert.Null(ranked.Get(FullArena.Second.Id));
        Assert.Null(ranked.Get(Third.Id));
        OwnershipAudit.Expect(database);
    }

    // Only a single delete takes the held blocks: a write batch of one delete, which reaches the coordinator in
    // an arena that is full but whose budget has room, is refused for memory and leaves them as they were.
    [Fact]
    public async Task Batch_of_one_delete_in_a_full_arena_is_refused_for_memory_and_takes_no_held_block()
    {
        await using var database = await FullArena.OpenEmptyAsync(FullArena.Schema, new CountingNativeAllocator());
        var ranked = database.Set<IndexSchema.Ranked>();
        await ranked.InsertAsync(FullArena.Second).AsTask().WaitAsync(Bound);
        await FullArena.FillAsync(database);
        FullArena.ExpectFull(database);
        var held = database.HeldNodeBlocks();

        var batch = database.CreateWriteBatch();
        batch.Delete("Ranked", FullArena.First.Id);

        await FullArena.ExpectRefusedAsync(batch.CommitAsync().AsTask());
        Assert.NotNull(ranked.Get(FullArena.First.Id));
        Assert.Equal(held, database.HeldNodeBlocks());
        OwnershipAudit.Expect(database);
    }

    // The delete of the only entity of Ranked empties its trees and takes no node, but reserves two in each index
    // from the held blocks. The drain frees the leaves of the emptied trees and the segments that held only its
    // root and its texts, and fillers take all of it again until one is refused. An insert after it needs one
    // node in each empty tree and finds no free slot of their size, nor a place for its root and its texts.
    [Fact]
    public async Task Insert_after_a_delete_that_took_the_held_blocks_in_a_full_arena_is_refused_for_memory()
    {
        await using var database = await FullArena.OpenEmptyAsync(FullArena.Schema, new CountingNativeAllocator());
        var ranked = database.Set<IndexSchema.Ranked>();
        var filled = await FullArena.FillAsync(database);
        FullArena.ExpectFull(database);
        Assert.Equal(0, database.ReservedNodeBytes());

        Assert.True((await ranked.DeleteAsync(FullArena.First.Id).AsTask().WaitAsync(Bound)).Changed);
        database.DrainRetired();
        var refilled = await FullArena.FillUntilRefusedAsync(database, filled + 1, FullArena.TagLength);
        var pools = database.ReservedNodeBytes() / IndexSchema.NodeBytes;
        var held = database.HeldNodeBlocks();

        var insert = await Record.ExceptionAsync(() => ranked.InsertAsync(Third).AsTask().WaitAsync(Bound));

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"After the delete and {refilled} fillers more: held {string.Join(", ", held)}, nodes in the pools {pools}; the insert {(insert is null ? "committed" : "ended with " + insert.Message)}, " +
            $"then held {string.Join(", ", database.HeldNodeBlocks())}, nodes in the pools {database.ReservedNodeBytes() / IndexSchema.NodeBytes}.");
        Assert.Equal(LatticeLimitEnum.Memory, Assert.IsType<LatticeException>(insert).Limit);
        Assert.Null(ranked.Get(Third.Id));
    }

    [Fact]
    public async Task Closed_master_that_is_kept_alive_after_a_delete_that_took_the_held_blocks_holds_neither_its_arena_nor_its_retirement()
    {
        var allocator = new CountingNativeAllocator();
        var database = await FullArena.OpenEmptyAsync(FullArena.Schema, allocator);
        var (arena, retired) = await DeleteThroughTheReserveAsync(database);

        await database.CloseAsync().AsTask().WaitAsync(Bound);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.Equal(0, database.Budget.Charged);
        allocator.ExpectEverythingReturned();
        Assert.False(arena.IsAlive, "The closed master kept alive holds its arena.");
        Assert.False(retired.IsAlive, "The closed master kept alive holds what its writes retired.");
        GC.KeepAlive(database);
    }

    // An entity of Ranked whose keys are new in every index, after First and Second.
    private static IndexSchema.Ranked Third => new() { Id = 3, Number = 3, Login = new string('c', 100), Region = "East" };

    // Fills the arena, deletes First through the reserve and returns weak references to the arena and the
    // retirement of the master, made in a method of its own so that no local of the caller holds them.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference Arena, WeakReference Retired)> DeleteThroughTheReserveAsync(EngineDatabase database)
    {
        await FullArena.FillAsync(database);
        FullArena.ExpectFull(database);
        await database.Set<IndexSchema.Ranked>().DeleteAsync(FullArena.First.Id).AsTask().WaitAsync(Bound);

        return (new WeakReference(database.Parts!.Arena), new WeakReference(database.Parts!.Retired));
    }

    // Writes fillers with a Tag of the length given from the id given on until the arena refuses one, and
    // returns the id after the last that was written.
    private static async Task<long> FillAsync(EngineDatabase database, long id, int tagLength)
    {
        var fillers = database.Set("Filler");

        while (true)
        {
            var record = new LatticeRecord(fillers.EntityType) { ["Id"] = id, ["Tag"] = $"{id:D6}".PadRight(tagLength, 't') };
            var refusal = await Record.ExceptionAsync(() => fillers.InsertAsync(record).AsTask().WaitAsync(Bound));

            if (refusal is not null)
            {
                Assert.Equal(LatticeErrorEnum.WriteRejected, Assert.IsType<LatticeException>(refusal).Error);
                return id;
            }

            id++;
        }
    }

    private static LatticeRecord MixedOf(ILatticeSet set, long id, string text) =>
        new(set.EntityType) { ["Id"] = id, ["Number"] = id, ["A"] = text, ["B"] = text, ["C"] = text, ["D"] = text };
}
