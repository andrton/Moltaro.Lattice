using Moltaro.Lattice.Tests.Keys;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.PartialUpdates;

namespace Moltaro.Lattice.Tests.ReadsAndWrites.Operations;

public sealed class OperationReplayTests
{
    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Keys_can_find_the_same_entity_without_identifying_the_same_request(bool forwarded, bool byClass)
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync(Stock.Schema());
        await master.Set<Stock>().InsertAsync(new Stock());
        await using var child = await TestDatabases.OpenChildAsync(master);
        var node = forwarded ? child : master;
        var stocks = node.Set<Stock>();
        var records = node.Set("Stock");
        var key = PrimaryKey.Create("sOUTH", 7L, "A");
        var width = PrimaryKey.Create("sOUTH", (short)7, "A");
        var spelling = PrimaryKey.Create("South", 7L, "A");
        Assert.NotEqual(key, width);
        Assert.NotEqual(key, spelling);
        Assert.True(stocks.TryGet(key, out _, out var revision));
        foreach (var alias in new[] { width, spelling })
        {
            Assert.True(stocks.TryGet(alias, out _, out var typed));
            Assert.True(records.TryGet(alias, out _, out var named));
            Assert.Equal(revision, typed);
            Assert.Equal(revision, named);
        }

        LatticeUpdate Edit(PrimaryKey target)
        {
            var update = byClass ? stocks.CreateUpdate(target) : records.CreateUpdate(target);
            update.Assign("Rank", 4);
            return update;
        }

        var changed = await Edit(key).CommitAsync(revision);
        var repeat = LatticeSession.ForRetry(changed.OperationId);
        Assert.True(stocks.TryGet(key, out _, out var next));
        Assert.NotEqual(revision, next);
        Assert.Equal(changed, await Edit(key).CommitAsync(revision, repeat));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => Edit(width).CommitAsync(revision, repeat));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => Edit(spelling).CommitAsync(revision, repeat));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => Edit(key).CommitAsync(next, repeat));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => Edit(key).CommitAsync(repeat));
        Assert.Equal(changed.Position, master.Position);

        var removed = byClass ? await stocks.DeleteAsync(key) : await records.DeleteAsync(key);
        var retry = LatticeSession.ForRetry(removed.OperationId);
        ValueTask<LatticeWriteResult> DeleteAsync(PrimaryKey target) =>
            byClass ? stocks.DeleteAsync(target, retry) : records.DeleteAsync(target, retry);

        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => DeleteAsync(width));
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => DeleteAsync(spelling));
        Assert.Equal(removed, await DeleteAsync(key));
        Assert.True(removed.Changed);
        Assert.Equal(removed.Position, master.Position);
        Assert.Null(stocks.Get(key));
    }

    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_repeat_binds_each_operand_and_its_order_and_recovers_command_results(bool forwarded, bool byClass)
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync(UpdateSchema.Schema);
        await master.Set<UpdateItem>().InsertAsync(UpdateSchema.Item("ada"));
        await using var child = await TestDatabases.OpenChildAsync(master);
        var node = forwarded ? child : master;
        var typed = node.Set<UpdateItem>();
        var records = node.Set("Item");
        LatticeUpdate Edit() => byClass ? typed.CreateUpdate("ada") : records.CreateUpdate("ada");

        var first = Edit();
        first.SetAdd("Tags", "MEMBER");
        first.ListAppend("Scores", (short)30);
        var result = await first.CommitAsync();
        var retry = LatticeSession.ForRetry(result.OperationId);
        var status = await node.GetOperationStatusAsync(result.OperationId);
        Assert.Equal(result, status.Result);
        Assert.Equal([false, true], status.CommandChanges);
        if (status.CommandChanges is IList<bool> list)
        {
            Assert.Throws<NotSupportedException>(() => list[0] = true);
        }

        var reordered = Edit();
        reordered.ListAppend("Scores", (short)30);
        reordered.SetAdd("Tags", "MEMBER");
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => reordered.CommitAsync(retry));

        var renamed = Edit();
        renamed.SetAdd("Tags", "Member");
        renamed.ListAppend("Scores", (short)30);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => renamed.CommitAsync(retry));

        var widened = Edit();
        widened.SetAdd("Tags", "MEMBER");
        widened.ListAppend("Scores", 30);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => widened.CommitAsync(retry));

        var exact = Edit();
        var member = exact.SetAdd("Tags", "MEMBER");
        var appended = exact.ListAppend("Scores", (short)30);
        Assert.Equal(result, await exact.CommitAsync(retry));
        Assert.False(member.Changed);
        Assert.True(appended.Changed);
        Assert.Equal([10, 20, 30], typed.Get("ada")!.Scores);
        Assert.Equal(result.Position, master.Position);
        Assert.Equal([false, true], (await master.GetOperationStatusAsync(result.OperationId)).CommandChanges);
    }

    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_keeps_its_original_rejection_even_after_the_unique_value_is_free(bool forwarded)
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync(Stock.Schema());
        var stocks = master.Set<Stock>();
        await stocks.InsertAsync(new Stock { Label = "Held" });
        await using var child = await TestDatabases.OpenChildAsync(master);
        var node = forwarded ? child : master;
        var session = new LatticeSession();
        ILatticeWriteBatch Batch(LatticeKeyPart absent, string label)
        {
            var batch = node.CreateWriteBatch();
            batch.Delete<Stock>(PrimaryKey.Create("South", absent, "A"));
            batch.Insert(new Stock { Number = 8, Label = label }.Record(node.Set("Stock")));
            return batch;
        }

        using var original = Batch(404L, "Held");
        var error = await TestData.ExpectErrorAsync(LatticeErrorEnum.UniqueConstraintViolation, () => original.CommitAsync(session));
        var id = Assert.IsType<LatticeOperationId>(error.OperationId);
        var released = await stocks.DeleteAsync(PrimaryKey.Create("South", 7, "A"), session);
        var status = await node.GetOperationStatusAsync(id);
        Assert.Equal(LatticeOperationStateEnum.Rejected, status.State);
        Assert.Equal(error.Error, status.Error);
        Assert.Equal(1, status.OperationIndex);
        Assert.Equal("ByLabel", status.IndexName);
        Assert.Null(status.CommandChanges);
        Assert.Null(status.Result);

        var retry = LatticeSession.ForRetry(id, session);
        using var other = Batch(404L, "Free");
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => other.CommitAsync(retry));
        using var width = Batch(404, "Held");
        await TestData.ExpectErrorAsync(LatticeErrorEnum.OperationConflict, () => width.CommitAsync(retry));

        using var repeat = Batch(404L, "Held");
        var refusal = await TestData.ExpectErrorAsync(error.Error, () => repeat.CommitAsync(retry));
        Assert.Equal(id, refusal.OperationId);
        Assert.Equal(status.IndexName, refusal.IndexName);
        Assert.Equal(status.OperationIndex, refusal.OperationIndex);
        Assert.Equal(PrimaryKey.Create("South", (short)8, "A"), Assert.IsType<PrimaryKey>(refusal.AttemptedKey));
        Assert.Equal(released.Position, master.Position);
        Assert.Empty(stocks.Enumerate());
    }
}
