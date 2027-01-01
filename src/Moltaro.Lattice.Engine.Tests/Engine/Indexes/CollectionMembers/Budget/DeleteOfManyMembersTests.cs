using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget;

// A single delete is never refused for memory (docs/decisions/write-admission.md, "Master writes under memory pressure"),
// though an entity of a thousand members may need a thousand entries removed: the reserve for one delete follows the most
// members an entity has and the height of the tree. Here the arena has no free slot of the size of a node and no free region,
// and the budget less than the estimate of a delete.
public sealed class DeleteOfManyMembersTests
{
    private const int Members = 1_000;

    private const int Region = Arena.MaxBlockSize;

    // Room for the blocks held for one delete, which are of the order of two for each member, and for fillers beside them.
    private static readonly ArenaOptions Options = new()
    {
        SegmentSize = Region,
        MemoryLimit = 32L * 1024 * 1024,
        NativeCapacityLimit = 96L * Region,
        ReservedSegments = 0,
    };

    public static TheoryData<bool, string> Cases => new MatrixTheoryData<bool, string>([true, false], ["as written", "after a recovery", "after the tree has grown"]);

    [Theory(Skip = SkipReason.MemberIndexes)]
    [MemberData(nameof(Cases))]
    public async Task Entity_of_a_thousand_members_is_deleted_when_arena_and_budget_are_full(bool allDifferent, string moment)
    {
        var provider = new ControlledProvider();
        await using var opened = await OpenAsync(provider, first: true);
        var database = opened;

        // Two of them, so that the second delete shows the reserve whole again.
        await InsertAsync(1, CodesOf(1));
        var height = IndexContents.Of(opened, "Coded", "ByCode").Height;
        await InsertAsync(2, CodesOf(2));

        if (moment == "after a recovery")
        {
            await opened.CloseAsync();
            database = await OpenAsync(provider, first: false);
        }

        await using var closing = database;

        if (moment == "after the tree has grown")
        {
            for (var id = 3L; id <= 1_500; id++)
            {
                await InsertAsync(id, Enumerable.Range(0, 5).Select(member => (id * 1_000) + member));
            }

            Assert.True(IndexContents.Of(database, "Coded", "ByCode").Height > height, $"The tree has the height {height} still.");
        }

        for (var id = 1L; id <= 2; id++)
        {
            database.DrainRetired();
            await FullArena.FillUntilRefusedAsync(database, id * 100_000, FullArena.TagLength, fewerThan: 8_000);
            Assert.Equal(0, database.Counters.Arena.FreeRegions);
            using var holder = HeldInventory.LeaveAbout(database, HeldInventory.UnitEstimate(1) - 8, out _);

            var deleted = await database.Set("Coded").DeleteAsync(id).AsTask().WaitAsync(Bound);

            Assert.True(deleted.Changed);
            Assert.Null(database.Set("Coded").Get(id));
            Assert.DoesNotContain(id, CodedSchema.FoundByCode(database, IndexKey.In<long>([.. CodesOf(id).Distinct()])));
        }

        OwnershipAudit.Expect(database);

        Task InsertAsync(long id, IEnumerable<long> codes) =>
            database.Set("Coded").InsertAsync(CodedSchema.RecordOf(database, id, codes)).AsTask().WaitAsync(Bound);

        // All different ones lie far apart, so that other entries come between them.
        IEnumerable<long> CodesOf(long id) => Enumerable.Range(1, Members).Select(member => allDifferent ? (member * 2_000L) + id : id);
    }

    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider, bool first)
    {
        var database = EngineDatabase.Create(provider.Options(first ? CodedSchema.Schema : null), new EngineTestInputs { Arena = Options, DisableBackgroundMaintenance = true });
        await database.OpenAsync().AsTask().WaitAsync(Bound);

        return database;
    }
}
