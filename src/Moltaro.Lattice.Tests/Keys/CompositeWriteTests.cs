namespace Moltaro.Lattice.Tests.Keys;

public sealed class CompositeWriteTests
{
    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task Saves_and_partial_writes_check_the_addressed_revision_and_preserve_every_key_field()
    {
        await using var database = await TestData.OpenMasterAsync(schema: Stock.Schema());
        var stocks = database.Set<Stock>();
        var records = database.Set("Stock");
        var key = PrimaryKey.Create("sOUTH", 7L, "A");
        object boxed = PrimaryKey.Create("ſouth", (short)7, "A");
        var session = new LatticeSession();

        var stock = new Stock { Rank = 1 };
        await records.InsertAsync(stock.Record(records), session);
        var original = (await stocks.GetAsync(key, session)).Revision;
        stock.Zone = "SOUTH";
        stock.Rank = 2;
        var duplicate = await TestData.ExpectErrorAsync(LatticeErrorEnum.DuplicateKey, () => stocks.InsertAsync(stock));
        Assert.Null(duplicate.AttemptedKey);
        await stocks.ReplaceAsync(stock, original, session);
        var conflict = await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict,
            () => records.ReplaceAsync(stock.Record(records), original));
        Assert.Null(conflict.AttemptedKey);
        var replaced = await records.GetAsync(boxed, session);
        Assert.Equal("South", replaced.Entity!["Zone"]);
        Assert.Equal(2, replaced.Entity["Rank"]);
        stock.Rank = 3;
        await records.ReplaceAsync(stock.Record(records), replaced.Revision, session);

        var typed = stocks.CreateUpdate(boxed);
        var named = records.CreateUpdate(key);
        foreach (var update in new[] { typed, named })
        {
            Assert.Throws<ArgumentException>(() => update.Assign("Zone", "South"));
            Assert.Throws<ArgumentException>(() => update.Assign("Number", 7));
            Assert.Throws<ArgumentException>(() => update.Assign("Code", "A"));
            Assert.Equal(0, update.Count);
        }

        var before = (await stocks.GetAsync(key, session)).Revision;
        var result = typed.Assign("Rank", 4);
        await typed.CommitAsync(before, session);
        Assert.True(result.Changed);
        named.Assign("Rank", 5);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => named.CommitAsync(before));
        var last = records.CreateUpdate(boxed);
        last.Assign("Label", "Last");
        await last.CommitAsync(session);
        Assert.Equal(4, stocks.Get(key)!.Rank);
        Assert.Equal("Last", stocks.Get(key)!.Label);
        Assert.Equal("South", records.Get(boxed)!["Zone"]);

        stock.Code = "a";
        await TestData.ExpectErrorAsync(LatticeErrorEnum.NotFound, () => stocks.ReplaceAsync(stock));
        await records.UpsertAsync(stock.Record(records), session);
        stock.Rank = 6;
        await stocks.UpsertAsync(stock, session);
        Assert.Equal(6, records.Get(PrimaryKey.Create("South", 7, "a"))!["Rank"]);
        Assert.Equal(4, stocks.Get(key)!.Rank);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => stocks.DeleteAsync(key, original));
        var current = (await stocks.GetAsync(key, session)).Revision;
        Assert.True((await records.DeleteAsync(boxed, current, session)).Changed);
        Assert.False((await stocks.DeleteAsync(key, session)).Changed);
        var absent = stocks.CreateUpdate(key);
        absent.Assign("Rank", 7);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.NotFound, () => absent.CommitAsync());
        Assert.True((await stocks.DeleteAsync(PrimaryKey.Create("south", 7, "a"))).Changed);
        Assert.Empty(records.Enumerate());
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_detects_aliases_at_addition_and_commits_distinct_addresses_together(bool forwarded)
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback, Stock.Schema());
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var database = forwarded ? child : master;
        var stocks = database.Set<Stock>();
        var records = database.Set("Stock");
        var session = new LatticeSession();
        var key = PrimaryKey.Create("ſOUTH", 7UL, "A");
        object other = PrimaryKey.Create("south", (short)7, "B");

        using var insert = database.CreateWriteBatch();
        insert.Insert(new Stock { Rank = 1 });
        Assert.Throws<ArgumentException>(() => insert.Delete("Stock", key));
        Assert.Throws<ArgumentException>(() => insert.Upsert(new Stock { Zone = "SOUTH" }.Record(records)));
        var duplicate = records.CreateUpdate(key);
        duplicate.Assign("Rank", 9);
        Assert.Throws<ArgumentException>(() => insert.Update(duplicate));
        Assert.Equal(1, insert.Count);
        insert.Insert(new Stock { Code = "B", Rank = 2 }.Record(records));
        insert.Upsert(new Stock { Code = "C" });
        insert.Upsert(new Stock { Code = "D" }.Record(records));
        await insert.CommitAsync(session);

        var first = await stocks.GetAsync(key, session);
        var second = await records.GetAsync(other, session);
        using var replacement = database.CreateWriteBatch();
        replacement.Replace(new Stock { Zone = "SOUTH", Rank = 3 }, first.Revision);
        replacement.Replace(new Stock { Code = "B", Rank = 4 }.Record(records), second.Revision);
        await replacement.CommitAsync(session);
        Assert.Equal("South", records.Get(key)!["Zone"]);
        Assert.Equal(3, stocks.Get(key)!.Rank);
        Assert.Equal(4, records.Get(other)!["Rank"]);

        var typed = stocks.CreateUpdate(key);
        var named = records.CreateUpdate(other);
        typed.Assign("Rank", 5);
        named.Assign("Rank", 6);
        using var edit = database.CreateWriteBatch();
        edit.Update(typed, (await records.GetAsync(key, session)).Revision);
        edit.Update(named);
        edit.Delete<Stock>(PrimaryKey.Create("South", 7, "C"));
        edit.Delete("Stock", PrimaryKey.Create("South", 7, "D"));
        await edit.CommitAsync(session);

        using var stale = database.CreateWriteBatch();
        stale.Delete("Stock", key);
        stale.Delete<Stock>(other, second.Revision);
        var error = await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => stale.CommitAsync());
        Assert.Equal(1, error.OperationIndex);
        Assert.Null(error.AttemptedKey);

        foreach (var node in new[] { master, child })
        {
            Assert.Equal(5, (await node.Set<Stock>().GetAsync(key, session)).Entity!.Rank);
            Assert.Equal(6, node.Set("Stock").Get(other)!["Rank"]);
            Assert.Equal(2, node.Set<Stock>().Enumerate().Count());
        }

        using var delete = database.CreateWriteBatch();
        delete.Delete<Stock>(key, (await stocks.GetAsync(key, session)).Revision);
        delete.Delete("Stock", other, (await records.GetAsync(other, session)).Revision);
        await delete.CommitAsync(session);
        Assert.Empty(stocks.Enumerate());
        Assert.Empty(master.Set("Stock").Enumerate());
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task A_wait_observes_the_write_or_cancellation_and_a_close_is_reported_by_the_task()
    {
        var database = await TestData.OpenMasterAsync(schema: Stock.Schema());
        var stocks = database.Set<Stock>();
        var records = database.Set("Stock");
        var key = PrimaryKey.Create("SOUTH", 7L, "A");
        await using (database)
        {
            var initial = await stocks.InsertAsync(new Stock());
            var ahead = new LatticeSession(TestData.Ahead(initial.Position)) { SynchronizationTimeout = TestWait.Bound };
            var read = stocks.GetAsync(key, ahead);
            var view = records.ViewAsync(key, ahead, static row => row["Rank"].Get<int>());
            Assert.False(read.IsCompleted);
            Assert.False(view.IsCompleted);
            await records.ReplaceAsync(new Stock { Rank = 3 }.Record(records));
            Assert.Equal(3, (await read).Entity!.Rank);
            Assert.Equal(3, (await view).Result);

            var future = new LatticeSession(TestData.Ahead(ahead.MinPosition!.Value)) { SynchronizationTimeout = TestWait.Bound };
            using var cancel = new CancellationTokenSource();
            var waiting = records.GetAsync(key, future, cancel.Token);
            var viewing = stocks.ViewAsync(key, future, static (StockView row) => row.Rank, cancel.Token);
            var deletion = stocks.DeleteAsync(key, future, cancel.Token);
            Assert.False(waiting.IsCompleted);
            Assert.False(viewing.IsCompleted);
            Assert.False(deletion.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => viewing.AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => deletion.AsTask());
            var cancelled = records.DeleteAsync(key, cancel.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.AsTask());
            Assert.NotNull(stocks.Get(key));
        }

        var closedRead = stocks.GetAsync(key, new LatticeSession());
        var closedWrite = records.DeleteAsync(key);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => closedRead.AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => closedWrite.AsTask());
        Assert.Throws<ArgumentException>(() => { _ = stocks.GetAsync(default(PrimaryKey), new LatticeSession()); });
    }
}
