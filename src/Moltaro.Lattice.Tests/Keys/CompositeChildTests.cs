namespace Moltaro.Lattice.Tests.Keys;

public sealed class CompositeChildTests
{
    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData("Utf8", "Plain")]
    [InlineData("Utf8", "Dictionary")]
    [InlineData("Utf16", "Plain")]
    [InlineData("Utf16", "Dictionary")]
    public async Task Load_forwarding_and_following_preserve_each_key_and_its_indexes(string encoding, string storage)
    {
        var schema = Stock.Schema(encoding, storage);
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback, schema);
        var stocks = master.Set<Stock>();
        var text = new string('s', 65_503) + "𐐀";
        var other = new string('ſ', 65_503) + "𐐨";
        var code = new string('x', 65_503) + "😀";
        var key = PrimaryKey.Create(other, 7L, code);
        var existing = new Stock { Zone = text, Code = code, Rank = 1, Label = "Before" };
        await stocks.InsertAsync(existing);
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var records = child.Set("Stock");
        var forwarded = child.Set<Stock>();
        Assert.Equal(schema.Fingerprint, child.Schema.Fingerprint);
        Assert.Equal(schema.EntityTypes[0].LayoutFingerprint, records.EntityType.LayoutFingerprint);
        Assert.Equal([7, 2, 4], records.EntityType.PrimaryKey.Select(field => field.Id));
        Assert.Equal(text, forwarded.Get(key)!.Zone);
        Assert.Equal(code, Assert.Single(records.Index("ByLabel").Find(IndexKey.Equal("Before")))["Code"]);

        var session = new LatticeSession();
        var update = stocks.CreateUpdate(key);
        update.Assign("Rank", 2);
        await update.CommitAsync(session);
        Assert.Equal(2, (await records.GetAsync(key, session)).Entity!["Rank"]);

        var sparse = records.CreateUpdate((object)key);
        sparse.Assign("Label", "Changed");
        await sparse.CommitAsync(session);
        Assert.Empty(stocks.Index("ByLabel").Find(IndexKey.Equal("Before")));
        Assert.Equal(text, Assert.Single(stocks.Index("ByLabel").Find(IndexKey.Equal("Changed"))).Zone);
        existing.Zone = other;
        existing.Rank = 3;
        await forwarded.ReplaceAsync(existing, session);
        Assert.Equal(text, records.Get(key)!["Zone"]);
        Assert.Equal(text, stocks.Get(key)!.Zone);
        Assert.Equal(code, Assert.Single(forwarded.Index("ByRank").Find(IndexKey.Equal(3))).Code);

        var revision = (await forwarded.GetAsync(key, session)).Revision;
        Assert.True((await forwarded.DeleteAsync((object)key, revision, session)).Changed);
        Assert.Null(stocks.Get(key));
        Assert.Null(records.Get(key));
        await forwarded.InsertAsync(existing);
        Assert.Equal(other, stocks.Get(key)!.Zone);
        Assert.Equal(other, records.Get(key)!["Zone"]);
        await stocks.DeleteAsync(key, session);
        Assert.False((await records.GetAsync(key, session)).Found);
        Assert.Empty(forwarded.Index("ByRank").Find(IndexKey.All));
    }

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_unique_refusal_identifies_only_the_attempted_entity_in_declared_types_and_supplied_spelling(bool forwarded)
    {
        await using var master = await TestData.OpenMasterAsync(MasterAndChild.Loopback, Stock.Schema());
        var stocks = master.Set<Stock>();
        await stocks.InsertAsync(new Stock { Label = "Taken" });
        await stocks.InsertAsync(new Stock { Number = 8, Label = "Free" });
        var bins = master.Set("Bin");
        await bins.InsertAsync(new LatticeRecord(bins.EntityType) { ["Id"] = 1, ["Name"] = "One" });
        await using var child = await TestData.OpenChildAsync(master.ListenUri!);
        var node = forwarded ? child : master;
        var records = node.Set("Stock");
        var numbers = node.Set("Bin");

        var attempt = new Stock { Zone = "ſOUTH", Number = 8, Label = "Taken" };
        var expected = PrimaryKey.Create("ſOUTH", (short)8, "A");
        var refused = await TestData.ExpectErrorAsync(LatticeErrorEnum.UniqueConstraintViolation,
            () => node.Set<Stock>().ReplaceAsync(attempt));
        Assert.Equal(expected, Assert.IsType<PrimaryKey>(refused.AttemptedKey));
        Assert.Equal("ByLabel", refused.IndexName);
        Assert.Null(refused.OperationIndex);
        var update = records.CreateUpdate(PrimaryKey.Create("ſOUTH", 8UL, "A"));
        update.Assign("Label", "Taken");
        using var batch = node.CreateWriteBatch();
        batch.Insert(new LatticeRecord(numbers.EntityType) { ["Id"] = 3, ["Name"] = "Three" });
        batch.Update(update);
        var failure = await TestData.ExpectErrorAsync(LatticeErrorEnum.UniqueConstraintViolation, () => batch.CommitAsync());
        Assert.Equal(expected, Assert.IsType<PrimaryKey>(failure.AttemptedKey));
        Assert.Equal("ByLabel", failure.IndexName);
        Assert.Equal(1, failure.OperationIndex);
        Assert.Null(bins.Get(3));
        Assert.Equal("Free", stocks.Get(expected)!.Label);
        Assert.Equal("South", Assert.Single(records.Index("ByLabel").Find(IndexKey.Equal("Free")))["Zone"]);

        var bin = new LatticeRecord(numbers.EntityType) { ["Id"] = 2, ["Name"] = "One" };
        var single = await TestData.ExpectErrorAsync(LatticeErrorEnum.UniqueConstraintViolation, () => numbers.InsertAsync(bin));
        Assert.Equal((ushort)2, Assert.IsType<ushort>(single.AttemptedKey));
        Assert.Equal("ByName", single.IndexName);
        Assert.Null(single.OperationIndex);
        using var mixed = node.CreateWriteBatch();
        mixed.Delete<Stock>(expected);
        mixed.Insert(bin);
        var violation = await TestData.ExpectErrorAsync(LatticeErrorEnum.UniqueConstraintViolation, () => mixed.CommitAsync());
        Assert.Equal(1, violation.OperationIndex);
        Assert.Equal("ByName", violation.IndexName);
        Assert.Equal((ushort)2, Assert.IsType<ushort>(violation.AttemptedKey));
        Assert.NotNull(stocks.Get(expected));
        Assert.Null(bins.Get(2));
    }
}
