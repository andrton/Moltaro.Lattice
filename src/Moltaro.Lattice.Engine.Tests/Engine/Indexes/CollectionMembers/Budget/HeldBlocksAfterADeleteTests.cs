using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget;

// The blocks a master holds for the index nodes of one delete (docs/design/storage-and-maintenance.md, "The reserve for one
// delete"): the nodes a delete took of them and did not use go back to them, never into a standing reserve, so that no other
// write takes them. A delete removes an entry for each member, each in a publication of its own, and that holds after the
// last of them as after the only one of an index over fields.
public sealed class HeldBlocksAfterADeleteTests
{
    private const int Region = Arena.MaxBlockSize;

    // Entities of one code each, in ascending order, which fill their leaves one after the other.
    private const int OfOneCode = 140;

    // The entity whose delete needs every block held.
    private const long Largest = 1_001;

    private const int CodesOfLargest = 60;

    private const long Deleted = 1_002;

    // It has as many codes as the one deleted, so that the region of their blocks stays taken when that one goes.
    private const long Twin = 1_003;

    // So many fillers leave a region for the roots of more, and the arena holds fewer texts of them.
    private const int RootsOfFillers = 600;

    // The blocks of a node that come free once the delete has taken its own, more than it takes of the held ones.
    private const int RoomBehindTheDelete = 40;

    private static readonly ArenaOptions Options = new()
    {
        SegmentSize = Region,
        MemoryLimit = 32L * 1024 * 1024,
        NativeCapacityLimit = 12L * Region,
        ReservedSegments = 0,
    };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(20)]
    [InlineData(40)]
    public async Task Held_blocks_are_whole_again_after_a_delete_of_several_members_in_a_full_arena(int members)
    {
        await using var database = await OpenFullAsync(members);
        var held = database.HeldNodeBlocks();

        Assert.True((await database.Set("Coded").DeleteAsync(Deleted).AsTask().WaitAsync(Bound)).Changed);
        database.DrainRetired();

        Assert.Equal(held, database.HeldNodeBlocks());
        OwnershipAudit.Expect(database);
    }

    // An insert of one code into a full leaf splits it, so the tree keeps a node more. It would be one of the held blocks if
    // the delete had left them in the pool, and the delete of the largest entity needs them all.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(20)]
    [InlineData(40)]
    public async Task Largest_entity_is_deleted_in_a_full_arena_after_a_delete_of_several_members_and_inserts_that_split(int members)
    {
        await using var database = await OpenFullAsync(members);
        var coded = database.Set("Coded");

        Assert.True((await coded.DeleteAsync(Deleted).AsTask().WaitAsync(Bound)).Changed);
        database.DrainRetired();

        await InsertUntilRefusedAsync(database, [205, 805, 405]);
        await FullArena.FillUntilRefusedAsync(database, 20_000, FullArena.TagLength, fewerThan: RootsOfFillers);
        database.DrainRetired();

        var failure = await Record.ExceptionAsync(() => coded.DeleteAsync(Largest).AsTask().WaitAsync(Bound));

        Assert.True(failure is null, $"The delete of an entity of {CodesOfLargest} members, one entity in one call, failed: {failure}");
        Assert.Null(coded.Get(Largest));
        OwnershipAudit.Expect(database);
    }

    // The write behind the delete is prepared while the store has the delete, and its withdrawal gives back what it reserved
    // itself. The removes of the delete are published afterwards, and still leave the pool nothing.
    [Fact]
    public async Task Nodes_a_delete_did_not_use_go_back_when_a_write_prepared_behind_it_was_withdrawn()
    {
        var store = new ControlledProvider();
        await using var database = await OpenFullAsync(members: 5, store);
        var coded = database.Set("Coded");
        var held = database.HeldNodeBlocks();

        await FullArena.FreeAsync(database, 1, RoomBehindTheDelete);
        var arena = database.Parts!.Arena;
        var room = TakeNodes(arena);

        using var commit = new HeldEngineCallback();
        store.Committing = _ => commit.HoldAsync();
        var delete = coded.DeleteAsync(Deleted).AsTask();
        await commit.ReachedAsync(delete);
        store.Committing = null;

        Array.ForEach(room, arena.Free);
        var reserved = database.ReservedNodeBytes();
        using var cancellation = new CancellationTokenSource();
        var behind = coded.DeleteAsync(1L, cancellation.Token).AsTask();

        Assert.True(database.ReservedNodeBytes() > reserved, "The write behind the delete is not prepared.");

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => behind.WaitAsync(Bound));
        commit.Release();

        Assert.True((await delete.WaitAsync(Bound)).Changed);
        Assert.Equal(0, database.ReservedNodeBytes());

        database.DrainRetired();

        Assert.Equal(held, database.HeldNodeBlocks());
        OwnershipAudit.Expect(database);
    }

    private static ArenaAddress[] TakeNodes(Arena arena)
    {
        var nodes = new ArenaAddress[RoomBehindTheDelete];

        foreach (ref var node in nodes.AsSpan())
        {
            Assert.True(arena.TryAllocatePrepared(IndexSchema.NodeBytes - BlockHeader.Size, BlockKindEnum.IndexNode, default, out node));
        }

        return nodes;
    }

    // An entity of each code, until the arena refuses one.
    private static async Task InsertUntilRefusedAsync(EngineDatabase database, IEnumerable<long> codes)
    {
        foreach (var code in codes)
        {
            var refusal = await Record.ExceptionAsync(() => InsertAsync(database, 2_000 + code, [code]));

            if (refusal is not null)
            {
                Assert.Equal(LatticeErrorEnum.WriteRejected, Assert.IsType<LatticeException>(refusal).Error);

                return;
            }
        }
    }

    private static async Task<EngineDatabase> OpenFullAsync(int members, ControlledProvider? store = null)
    {
        var database = EngineDatabase.Create((store ?? new()).Options(CodedSchema.Schema), new EngineTestInputs { Arena = Options, DisableBackgroundMaintenance = true });
        await database.OpenAsync().AsTask().WaitAsync(Bound);
        var fillers = database.Set("Filler");

        // One text for all of them, so that what fills the arena then is texts alone.
        for (var id = 10_000L; id < 10_000 + RootsOfFillers; id++)
        {
            await fillers.InsertAsync(new LatticeRecord(fillers.EntityType) { ["Id"] = id, ["Tag"] = "one text" }).AsTask().WaitAsync(Bound);
        }

        for (var id = 1L; id <= OfOneCode; id++)
        {
            await InsertAsync(database, id, [id * 10]);
        }

        await InsertAsync(database, Largest, Enumerable.Range(0, CodesOfLargest).Select(member => 100_000L + (member * 10)));
        await InsertAsync(database, Deleted, Enumerable.Range(0, members).Select(member => 200_000L + (member * 10)));
        await InsertAsync(database, Twin, Enumerable.Range(0, members).Select(member => 300_000L + (member * 10)));

        for (var id = 10_001L; id < 10_000 + RootsOfFillers; id++)
        {
            await fillers.DeleteAsync(id).AsTask().WaitAsync(Bound);
        }

        database.DrainRetired();
        await FullArena.FillUntilRefusedAsync(database, 1, FullArena.TagLength, fewerThan: RootsOfFillers);
        database.DrainRetired();
        Assert.Equal(0, database.Counters.Arena.FreeRegions);

        return database;
    }

    private static Task InsertAsync(EngineDatabase database, long id, IEnumerable<long> codes) =>
        database.Set("Coded").InsertAsync(CodedSchema.RecordOf(database, id, codes)).AsTask().WaitAsync(Bound);
}
