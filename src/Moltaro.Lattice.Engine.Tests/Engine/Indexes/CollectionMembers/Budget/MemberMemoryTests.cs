using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Budget;

// The entries of an index over members and the memory in which a write finds those that came and went are counted under the
// budget, and a write refused at any point of its preparation gives back all of it (docs/decisions/write-admission.md, Q14).
public sealed class MemberMemoryTests
{
    private const long Limit = 4L * InstanceBudget.Segment;

    private const int Members = 200;

    [Theory]
    [InlineData("Int64")]
    [InlineData("Region")]
    public async Task Database_at_rest_after_any_writes_is_charged_for_exactly_what_it_holds_and_closed_for_nothing(string type)
    {
        var allocator = new CountingNativeAllocator();
        var data = new ShelfData(ShelfAccess.Of(type), seed: 5, shelves: 60);
        var database = await InstanceBudget.OpenAsync(Limit, allocator, schema: data.Schema);
        var budget = database.Budget;

        try
        {
            await ShelfWrites.InsertAsync(database, data);

            for (var round = 0; round < 5; round++)
            {
                await ShelfWrites.ChangeAsync(database, data, changes: 30);
                database.DrainRetired();
                HeldInventory.ExpectAtRest(database, allocator);
            }

            OwnershipAudit.Expect(database);
        }
        finally
        {
            await database.CloseAsync().AsTask().WaitAsync(Bound);
        }

        Assert.Equal(0, budget.Charged);
        allocator.ExpectEverythingReturned();
    }

    // The standing reserve (docs/design/ordered-index.md), of an entity type that has no other index. The first leaf takes the one
    // node that the insert needs itself, so what is left was topped up.
    [Fact]
    public async Task Index_over_members_keeps_nodes_for_the_next_write_once_a_write_changed_it()
    {
        await using var database = await EngineMaster.OpenAsync(CodedSchema.Schema);

        await database.Set("Coded").InsertAsync(CodedSchema.RecordOf(database, id: 1, codes: [10]));

        Assert.True(database.ReservedNodeBytes() > 0, "The pool of the index was not topped up.");
    }

    // The room under the limit grows step by step from none until the write goes through, so that it is refused at one step of its
    // preparation after the other. Every write has as many members as the largest entity, so none raises the reserve of a delete.
    [Theory]
    [InlineData("insert")]
    [InlineData("replace")]
    [InlineData("partial update")]
    [InlineData("batch")]
    public async Task Write_refused_for_memory_at_any_point_of_its_preparation_leaves_the_database_as_it_was(string write)
    {
        const int Steps = 80;
        var allocator = new CountingNativeAllocator();
        await using var database = await InstanceBudget.OpenAsync(Limit, allocator, schema: CodedSchema.Schema);
        var coded = database.Set("Coded");

        foreach (var id in new[] { 1L, 2L })
        {
            await coded.InsertAsync(Of(id, version: 0));
        }

        // The first time the structures of the database grow to what the write needs.
        await WriteAsync();
        await UndoAsync();
        database.ResetBudgetPeak();
        var charged = database.InspectHeld().Charged;
        await WriteAsync();
        var need = database.InspectHeld().Peak - charged;
        await UndoAsync();

        // A write the engine refuses takes the reserves of every index with it, and a batch refused while it is built leaves them
        // (docs/design/write-path.md, "The refusal"). So one of the first kind comes before, and every refusal leaves its state.
        using (HeldInventory.LeaveAbout(database, 0, out _))
        {
            await InstanceBudget.RefusedAsync(coded.InsertAsync(Of(3, version: 0)).AsTask(), LatticeLimitEnum.Memory);
        }

        var held = HeldState.Of(database);
        var refusals = 0;

        for (var step = 0; step <= Steps; step++)
        {
            Exception? refusal;

            using (HeldInventory.LeaveAbout(database, step * (need + 1_024) / Steps, out _))
            {
                refusal = await Record.ExceptionAsync(WriteAsync);
            }

            // More room can refuse a later write again: every 128 of them need a new page of the receipts (OperationReceipts).
            if (refusal is null)
            {
                break;
            }

            var refused = Assert.IsType<LatticeException>(refusal);
            Assert.Equal((LatticeErrorEnum.WriteRejected, LatticeLimitEnum.Memory), (refused.Error, refused.Limit!.Value));
            refusals++;
            database.DrainRetired();

            held.ExpectHeldBy(database);
            HeldInventory.ExpectAtRest(database, allocator);
            Assert.Equal([1L, 2L], CodedSchema.FoundByCode(database, IndexKey.All));
            Assert.Equal([1L], CodedSchema.FoundByCode(database, IndexKey.Equal(CodeOf(1, 0, 0))));
        }

        Assert.True(refusals >= Steps / 4, $"Only {refusals} of {Steps} steps were refused of a write that takes {need} bytes.");
        Assert.True(refusals <= Steps, "The write was refused with room for all it takes.");
        OwnershipAudit.Expect(database);

        async Task WriteAsync()
        {
            switch (write)
            {
                case "insert":
                    await coded.InsertAsync(Of(3, version: 0)).AsTask().WaitAsync(Bound);
                    break;

                case "replace":
                    await coded.ReplaceAsync(Of(1, version: 1)).AsTask().WaitAsync(Bound);
                    break;

                case "partial update":
                    var update = coded.CreateUpdate(1L);
                    update.Assign("Codes", CodesOf(1, version: 1));
                    update.ListReplace("Words", 0, WordOf(1, 0, 1));
                    await update.CommitAsync().AsTask().WaitAsync(Bound);
                    break;

                default:
                    using (var batch = database.CreateWriteBatch())
                    {
                        batch.Replace(Of(1, version: 1));
                        batch.Replace(Of(2, version: 1));
                        batch.Insert(Of(3, version: 0));
                        await batch.CommitAsync().AsTask().WaitAsync(Bound);
                    }

                    break;
            }
        }

        async Task UndoAsync()
        {
            await coded.ReplaceAsync(Of(1, version: 0));
            await coded.ReplaceAsync(Of(2, version: 0));
            await coded.DeleteAsync(3L);
            database.DrainRetired();

            // A write also carries on a change of the size of the text table that it finds begun, and its end frees an array.
            // So none is left to the writes refused.
            MaintenanceStep.Run(database, parts => parts.Arena.Texts.Maintain(int.MaxValue));
        }

        LatticeRecord Of(long id, int version) =>
            CodedSchema.RecordOf(database, id, CodesOf(id, version), Enumerable.Range(0, 20).Select(place => WordOf(id, version, place)));
    }

    // Its root and its lists find a place, as those of an entity without a code do; only the nodes of its entries do not.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Write_whose_entries_find_no_node_in_a_full_arena_is_refused_and_leaves_nothing_behind(bool replaces)
    {
        var allocator = new CountingNativeAllocator();
        await using var database = await FullArena.OpenEmptyAsync(CodedSchema.Schema, allocator);
        var coded = database.Set("Coded");
        long[] numbers = [1, 2, 3, 4, 5, 6, 7, 8];
        long[] others = [11, 12, 13, 14, 15, 16, 17, 18];

        await coded.InsertAsync(CodedSchema.RecordOf(database, 1, numbers));
        Assert.True(await FullArena.FillUntilRefusedAsync(database, 1, FullArena.TagLength) > 0, "No filler fitted the arena.");
        FullArena.ExpectFull(database);

        // The premise: the same numbers in the List that no index covers fit.
        await coded.InsertAsync(CodedSchema.RecordOf(database, 2, [], others: others));
        await coded.DeleteAsync(2L);
        database.DrainRetired();

        await FullArena.ExpectRefusedAsync(WriteAsync());
        var held = HeldState.Of(database);
        await FullArena.ExpectRefusedAsync(WriteAsync());

        held.ExpectHeldBy(database);
        HeldInventory.ExpectAtRest(database, allocator);
        Assert.Equal([1L], CodedSchema.FoundByCode(database, IndexKey.Equal(8)));
        Assert.Empty(CodedSchema.FoundByCode(database, IndexKey.Equal(11)));
        OwnershipAudit.Expect(database);

        Task WriteAsync() => replaces
            ? coded.ReplaceAsync(CodedSchema.RecordOf(database, 1, others)).AsTask()
            : coded.InsertAsync(CodedSchema.RecordOf(database, 2, others)).AsTask();
    }

    private static List<long> CodesOf(long id, int version) => [.. Enumerable.Range(0, Members).Select(place => CodeOf(id, version, place))];

    // Half of the codes of an entity are those of its other version.
    private static long CodeOf(long id, int version, int place) => (id * 10_000) + (place % 2 == 0 ? place + (version * 1_000) : place);

    // Every other word is longer than an entry of an index holds itself.
    private static string WordOf(long id, int version, int place) => $"{id}-{version}-{place}".PadRight(place % 2 == 0 ? 100 : 10, 'w');
}
