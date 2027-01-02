using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget.Probes;

// The blocks a master holds for the index nodes of one delete (docs/design/storage-and-maintenance.md, "The reserve for one
// delete"), when the delete that takes them removes several entries from one tree: what it did not use goes back to them,
// never into a standing reserve, so that no other write takes them and the next delete finds them whole.
public sealed class HeldBlocksOfMembersProbes(ITestOutputHelper output)
{
    private const int Region = Arena.MaxBlockSize;

    // Entities of one code each, in ascending order, which fill their leaves one after the other.
    private const int Single = 140;

    // The entity whose delete needs every block held.
    private const long Largest = 1_001;

    private const int LargestMembers = 60;

    private const long Deleted = 1_002;

    // It has as many codes as the one deleted, so that the region of their blocks stays taken when that one goes.
    private const long Twin = 1_003;

    // So many fillers leave a region for the roots of more, and the regions of the arena hold fewer texts of them.
    private const int RootsOfFillers = 600;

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
    [InlineData(8)]
    [InlineData(20)]
    public async Task Held_blocks_are_whole_again_after_a_delete_of_several_members_in_a_full_arena(int members)
    {
        await using var database = await OpenFullAsync(members);
        var held = database.HeldNodeBlocks();

        Assert.True((await database.Set("Coded").DeleteAsync(Deleted).AsTask().WaitAsync(Bound)).Changed);
        database.DrainRetired();

        Show(database, $"{members} members deleted, {string.Join(", ", held)} held before");
        Assert.Equal(held, database.HeldNodeBlocks());
        OwnershipAudit.Expect(database);
    }

    // An insert with one code inside a full leaf splits it, so that the tree keeps a node more: one of those the delete left in
    // the pool. The next one is refused, which empties the pools. With one member deleted the first one is refused already.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(20)]
    [InlineData(40)]
    public async Task Largest_entity_is_deleted_in_a_full_arena_after_a_delete_of_several_members_and_inserts_that_split(int members)
    {
        await using var database = await OpenFullAsync(members);
        var coded = database.Set("Coded");
        Show(database, "the arena is full");

        Assert.True((await coded.DeleteAsync(Deleted).AsTask().WaitAsync(Bound)).Changed);
        database.DrainRetired();
        Show(database, $"{members} members deleted");

        foreach (var code in new[] { 205L, 805L, 405L })
        {
            var refusal = await Record.ExceptionAsync(() => coded.InsertAsync(CodedSchema.RecordOf(database, 2_000 + code, [code])).AsTask().WaitAsync(Bound));
            Show(database, $"the insert of the code {code} was {refusal?.Message ?? "admitted"}");

            if (refusal is not null)
            {
                Assert.Equal(LatticeErrorEnum.WriteRejected, Assert.IsType<LatticeException>(refusal).Error);
                break;
            }
        }

        var filled = await FullArena.FillUntilRefusedAsync(database, 20_000, FullArena.TagLength, fewerThan: RootsOfFillers);
        database.DrainRetired();
        Show(database, $"{filled} fillers more");

        var failure = await Record.ExceptionAsync(() => coded.DeleteAsync(Largest).AsTask().WaitAsync(Bound));
        Show(database, "the delete of the largest entity ended");

        Assert.True(failure is null, $"The delete of an entity of {LargestMembers} members, one entity in one call, failed: {failure}");
        Assert.Null(coded.Get(Largest));
        OwnershipAudit.Expect(database);
    }

    private static async Task<EngineDatabase> OpenFullAsync(int members)
    {
        var database = EngineDatabase.Create(new ControlledProvider().Options(CodedSchema.Schema), new EngineTestInputs { Arena = Options, DisableBackgroundMaintenance = true });
        await database.OpenAsync().AsTask().WaitAsync(Bound);
        var fillers = database.Set("Filler");

        // One text for all of them, so that what fills the arena then is texts alone.
        for (var id = 10_000L; id < 10_000 + RootsOfFillers; id++)
        {
            await fillers.InsertAsync(new LatticeRecord(fillers.EntityType) { ["Id"] = id, ["Tag"] = "one text" }).AsTask().WaitAsync(Bound);
        }

        for (var id = 1L; id <= Single; id++)
        {
            await InsertAsync(id, [id * 10]);
        }

        await InsertAsync(Largest, Enumerable.Range(0, LargestMembers).Select(member => 100_000L + (member * 10)));
        await InsertAsync(Deleted, Enumerable.Range(0, members).Select(member => 200_000L + (member * 10)));
        await InsertAsync(Twin, Enumerable.Range(0, members).Select(member => 300_000L + (member * 10)));

        for (var id = 10_001L; id < 10_000 + RootsOfFillers; id++)
        {
            await fillers.DeleteAsync(id).AsTask().WaitAsync(Bound);
        }

        database.DrainRetired();
        await FullArena.FillUntilRefusedAsync(database, 1, FullArena.TagLength, fewerThan: RootsOfFillers);
        database.DrainRetired();
        Assert.Equal(0, database.Counters.Arena.FreeRegions);

        return database;

        Task InsertAsync(long id, IEnumerable<long> codes) => database.Set("Coded").InsertAsync(CodedSchema.RecordOf(database, id, codes)).AsTask().WaitAsync(Bound);
    }

    private void Show(EngineDatabase database, string what)
    {
        var contents = IndexContents.Of(database, "Coded", "ByCode");

        output.WriteLine($"{what}. Held: {string.Join(", ", database.HeldNodeBlocks())}; in the pools {database.ReservedNodeBytes()} bytes; the tree has {contents.Height} levels and {contents.Nodes} nodes, its leaves {string.Join(" ", contents.LeafCounts)} entries; free regions {database.Counters.Arena.FreeRegions}.");
    }
}
