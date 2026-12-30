namespace Moltaro.Lattice.Tests.Keys;

public sealed class CompositeWriteTests
{
    [Fact]
    public async Task Saves_and_partial_writes_check_the_addressed_revision_and_preserve_every_key_field()
    {
        await using var database = await TestData.OpenMasterAsync(schema: Stock.Schema());
        var stocks = database.Set<Stock>();
        var records = database.Set("Stock");
        var key = PrimaryKey.Create("sOUTH", 7L, "A");
        object boxed = PrimaryKey.Create("ſouth", (short)7, "A");

        var stock = new Stock { Rank = 1 };
        await records.InsertAsync(stock.Record(records));
        Assert.True(stocks.TryGet(key, out _, out var original));
        stock.Zone = "SOUTH";
        stock.Rank = 2;
        var duplicate = await TestData.ExpectErrorAsync(LatticeErrorEnum.DuplicateKey, () => stocks.InsertAsync(stock));
        Assert.Null(duplicate.AttemptedKey);
        await stocks.ReplaceAsync(stock);
        var outdated = records.CreateUpdate(boxed);
        outdated.Assign("Rank", 2);
        var conflict = await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict,
            () => outdated.CommitAsync(original));
        Assert.Null(conflict.AttemptedKey);
        Assert.True(records.TryGet(boxed, out var replaced));
        Assert.Equal("South", replaced["Zone"]);
        Assert.Equal(2, replaced["Rank"]);
        stock.Rank = 3;
        await records.ReplaceAsync(stock.Record(records));

        var typed = stocks.CreateUpdate(boxed);
        var named = records.CreateUpdate(key);
        foreach (var update in new[] { typed, named })
        {
            Assert.Throws<ArgumentException>(() => update.Assign("Zone", "South"));
            Assert.Throws<ArgumentException>(() => update.Assign("Number", 7));
            Assert.Throws<ArgumentException>(() => update.Assign("Code", "A"));
            Assert.Equal(0, update.Count);
        }

        Assert.True(stocks.TryGet(key, out _, out var before));
        var result = typed.Assign("Rank", 4);
        await typed.CommitAsync(before);
        Assert.True(result.Changed);
        named.Assign("Rank", 5);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => named.CommitAsync(before));
        var last = records.CreateUpdate(boxed);
        last.Assign("Label", "Last");
        await last.CommitAsync();
        Assert.Equal(4, stocks.Get(key)!.Rank);
        Assert.Equal("Last", stocks.Get(key)!.Label);
        Assert.Equal("South", records.Get(boxed)!["Zone"]);

        stock.Code = "a";
        await TestData.ExpectErrorAsync(LatticeErrorEnum.NotFound, () => stocks.ReplaceAsync(stock));
        await records.UpsertAsync(stock.Record(records));
        stock.Rank = 6;
        await stocks.UpsertAsync(stock);
        Assert.Equal(6, records.Get(PrimaryKey.Create("South", 7, "a"))!["Rank"]);
        Assert.Equal(4, stocks.Get(key)!.Rank);
        Assert.True((await records.DeleteAsync(boxed)).Changed);
        Assert.False((await stocks.DeleteAsync(key)).Changed);
        var absent = stocks.CreateUpdate(key);
        absent.Assign("Rank", 7);
        await TestData.ExpectErrorAsync(LatticeErrorEnum.NotFound, () => absent.CommitAsync());
        Assert.True((await stocks.DeleteAsync(PrimaryKey.Create("south", 7, "a"))).Changed);
        Assert.Empty(records.Enumerate());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_detects_aliases_at_addition_and_commits_distinct_addresses_together(bool forwarded)
    {
        await using var master = await TestData.OpenMasterAsync(LoopbackAddresses.NextListenUri(), Stock.Schema());
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var database = forwarded ? child : master;
        var stocks = database.Set<Stock>();
        var records = database.Set("Stock");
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
        await insert.CommitAsync();

        Assert.True(records.TryGet(other, out _, out var second));
        using var replacement = database.CreateWriteBatch();
        replacement.Replace(new Stock { Zone = "SOUTH", Rank = 3 });
        replacement.Replace(new Stock { Code = "B", Rank = 4 }.Record(records));
        await replacement.CommitAsync();
        Assert.Equal("South", records.Get(key)!["Zone"]);
        Assert.Equal(3, stocks.Get(key)!.Rank);
        Assert.Equal(4, records.Get(other)!["Rank"]);

        var typed = stocks.CreateUpdate(key);
        var named = records.CreateUpdate(other);
        typed.Assign("Rank", 5);
        named.Assign("Rank", 6);
        using var edit = database.CreateWriteBatch();
        Assert.True(records.TryGet(key, out _, out var current));
        edit.Update(typed, current);
        edit.Update(named);
        edit.Delete<Stock, PrimaryKey>(PrimaryKey.Create("South", 7, "C"));
        edit.Delete("Stock", PrimaryKey.Create("South", 7, "D"));
        var edited = await edit.CommitAsync();

        using var stale = database.CreateWriteBatch();
        stale.Delete("Stock", key);
        var outdated = stocks.CreateUpdate(other);
        outdated.Assign("Rank", 7);
        stale.Update(outdated, second);
        var error = await TestData.ExpectErrorAsync(LatticeErrorEnum.RevisionConflict, () => stale.CommitAsync());
        Assert.Equal(1, error.OperationIndex);
        Assert.Null(error.AttemptedKey);

        await child.WaitForPositionAsync(edited.Position);

        foreach (var node in new[] { master, child })
        {
            Assert.Equal(5, node.Set<Stock>().Get(key)!.Rank);
            Assert.Equal(6, node.Set("Stock").Get(other)!["Rank"]);
            Assert.Equal(2, node.Set<Stock>().Enumerate().Count());
        }

        using var delete = database.CreateWriteBatch();
        delete.Delete<Stock, PrimaryKey>(key);
        delete.Delete("Stock", other);
        await delete.CommitAsync();
        Assert.Empty(stocks.Enumerate());
        Assert.Empty(master.Set("Stock").Enumerate());
    }
}
