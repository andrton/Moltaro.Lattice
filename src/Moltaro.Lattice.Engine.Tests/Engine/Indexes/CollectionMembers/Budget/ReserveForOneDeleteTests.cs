using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget;

// The reserve for one delete follows the data of an index over members (docs/decisions/write-admission.md, "Master writes
// under memory pressure"): it rises with the most members one entity has and with the levels of the tree, whatever write
// brings them, does not fall while the database is open, and is left as it was by a write that is refused.
public sealed class ReserveForOneDeleteTests
{
    private const int Few = 3;

    private const int Many = 400;

    [Theory(Skip = SkipReason.MemberIndexes)]
    [InlineData("insert")]
    [InlineData("replace")]
    [InlineData("replace that adds equal members alone")]
    [InlineData("replace that adds members in the other index")]
    [InlineData("partial update")]
    [InlineData("batch")]
    public async Task Both_parts_rise_with_the_most_members_an_entity_was_given_and_do_not_fall_when_it_goes(string write)
    {
        await using var database = await EngineMaster.OpenWithoutMaintenanceAsync(CodedSchema.Schema);
        var coded = database.Set("Coded");
        await coded.InsertAsync(Of(1, CodesOf(1, Few)));
        await coded.InsertAsync(Of(2, CodesOf(2, Few)));
        var few = ReserveOf(database);

        // The premise: another entity with as many members needs no more.
        await coded.InsertAsync(Of(3, CodesOf(3, Few)));
        Assert.Equal(few, ReserveOf(database));

        await WriteAsync();
        var many = ReserveOf(database);
        Assert.True(many.Blocks >= NodePool.NodesOfOneRemove * Many, $"{many.Blocks} blocks are held for a delete that removes up to {Many} entries.");
        Assert.True(many.Headroom > few.Headroom, $"The bytes of the reserve are {many.Headroom - few.Headroom} more for an entity of {Many} members than for one of {Few}.");

        foreach (var id in new[] { 1L, 2L, 3L, 4L })
        {
            await coded.DeleteAsync(id);
        }

        database.DrainRetired();
        Assert.Equal(many, ReserveOf(database));

        async Task WriteAsync()
        {
            switch (write)
            {
                case "insert":
                    await coded.InsertAsync(Of(4, CodesOf(4, Many)));
                    break;

                case "replace":
                    await coded.ReplaceAsync(Of(1, CodesOf(1, Many)));
                    break;

                case "replace that adds equal members alone":
                    await coded.ReplaceAsync(Of(1, [.. CodesOf(1, Few), .. Enumerable.Repeat(CodesOf(1, 1).Single(), Many - Few)]));
                    break;

                case "replace that adds members in the other index":
                    await coded.ReplaceAsync(Of(1, CodesOf(1, Few), Enumerable.Range(0, Many).Select(word => $"word {word}")));
                    break;

                case "partial update":
                    var update = coded.CreateUpdate(1L);
                    update.Assign("Codes", CodesOf(1, Many));
                    await update.CommitAsync();
                    break;

                default:
                    using (var batch = database.CreateWriteBatch())
                    {
                        batch.Insert(Of(4, CodesOf(4, Few)));
                        batch.Replace(Of(1, CodesOf(1, Many)));
                        batch.Replace(Of(2, CodesOf(2, Few + 1)));
                        await batch.CommitAsync();
                    }

                    break;
            }
        }

        LatticeRecord Of(long id, IEnumerable<long> codes, IEnumerable<string>? words = null) => CodedSchema.RecordOf(database, id, codes, words);
    }

    // A delete can need the entries of its entity removed in both indexes, so the blocks are those of both together.
    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Blocks_are_those_of_every_index_of_the_entity_type_together()
    {
        await using var database = await EngineMaster.OpenWithoutMaintenanceAsync(CodedSchema.Schema);

        await database.Set("Coded").InsertAsync(CodedSchema.RecordOf(database, 1, CodesOf(1, Many), Enumerable.Range(0, Many).Select(word => $"word {word}")));

        Assert.True(ReserveOf(database).Blocks >= 2 * NodePool.NodesOfOneRemove * Many, $"{ReserveOf(database).Blocks} blocks are held for {Many} members in each of two indexes.");
    }

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Bytes_rise_when_the_tree_gains_a_level_with_no_entity_larger_than_before()
    {
        const int Codes = 20;
        const int MostEntities = 500;
        await using var database = await EngineMaster.OpenWithoutMaintenanceAsync(CodedSchema.Schema);
        var id = 0L;

        var two = await ReserveAtHeightAsync(2);
        var three = await ReserveAtHeightAsync(3);

        Assert.Equal(two.Blocks, three.Blocks);
        Assert.True(three.Headroom > two.Headroom, $"The reserve of a tree of three levels is {three.Headroom - two.Headroom} bytes more than that of one of two.");

        async Task<(long Headroom, int Blocks)> ReserveAtHeightAsync(int height)
        {
            while (IndexContents.Of(database, "Coded", "ByCode").Height < height)
            {
                id++;
                Assert.True(id <= MostEntities, $"The tree has no {height} levels with {MostEntities} entities.");
                await database.Set("Coded").InsertAsync(CodedSchema.RecordOf(database, id, CodesOf(id, Codes)));
            }

            return ReserveOf(database);
        }
    }

    // The room grows step by step until the insert fits. Its entry in the journal alone takes ten steps, so that it is what
    // does not fit in some of them.
    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Insert_refused_at_any_step_on_a_durable_master_leaves_the_reserve_as_it_was()
    {
        const int Step = 16 * 1024;
        const int MostSteps = 400;
        const int Unindexed = 20_000;
        var inputs = new EngineTestInputs
        {
            Arena = new ArenaOptions { SegmentSize = Arena.MaxBlockSize, MemoryLimit = 16L * 1024 * 1024, ReservedSegments = 0 },
            DisableBackgroundMaintenance = true,
        };
        await using var database = EngineDatabase.Create(new ControlledProvider().Options(CodedSchema.Schema), inputs);
        await database.OpenAsync().AsTask().WaitAsync(Bound);
        var coded = database.Set("Coded");
        await coded.InsertAsync(CodedSchema.RecordOf(database, 1, CodesOf(1, Few)));
        database.DrainRetired();
        var before = ReserveOf(database);
        var refusals = 0;

        for (; refusals < MostSteps; refusals++)
        {
            using var holder = HeldInventory.LeaveAbout(database, refusals * Step, out _);
            var refusal = await Record.ExceptionAsync(InsertAsync);

            if (refusal is null)
            {
                break;
            }

            var refused = Assert.IsType<LatticeException>(refusal);
            Assert.Equal((LatticeErrorEnum.WriteRejected, LatticeLimitEnum.Memory), (refused.Error, refused.Limit!.Value));
            Assert.Equal(before, ReserveOf(database));
        }

        Assert.NotNull(coded.Get(2L));
        Assert.True(ReserveOf(database).Blocks >= NodePool.NodesOfOneRemove * Many, $"{ReserveOf(database).Blocks} blocks are held for a delete that removes up to {Many} entries.");
        Assert.True(ReserveOf(database).Headroom > before.Headroom, "The insert raised no reserve.");

        Task InsertAsync() =>
            coded.InsertAsync(CodedSchema.RecordOf(database, 2, CodesOf(2, Many), others: CodesOf(3, Unindexed))).AsTask().WaitAsync(Bound);
    }

    private static IEnumerable<long> CodesOf(long id, int count) => Enumerable.Range(0, count).Select(code => (id * 10_000) + code);

    private static (long Headroom, int Blocks) ReserveOf(EngineDatabase database) =>
        (database.InspectHeld().Headroom, database.HeldNodeBlocks().Sum(size => size.Held));
}
