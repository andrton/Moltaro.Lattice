using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Tests.Storage.Values;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableLayoutTests
{
    private const string Pending = "Durable layout validation is incomplete.";

    [Theory(Skip = Pending)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unsupported_layout_never_reaches_store_initialization(bool index)
    {
        var schema = index ? WideIndex() : WideSchema.Compile("Oversized", decimals: 4_093, bytes: 9);
        var provider = new ControlledProvider();
        await using var master = LatticeDatabase.Create(provider.Options(schema));
        var error = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync().AsTask());
        Assert.Equal(LatticeErrorEnum.InvalidSchema, error.Error);
        Assert.Equal(0, provider.OpenCalls);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
    }

    [Theory(Skip = Pending)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_saved_layout_that_cannot_open_is_unavailable_even_with_a_supplied_schema(bool supply)
    {
        var catalog = await DurableCatalogTests.CatalogAsync(PieceSchema.Schema);
        using var buffer = new MemoryStream();
        buffer.Write(catalog, 0, 28);
        WideIndex().Save(buffer);
        var body = buffer.ToArray();
        var provider = new ControlledProvider { Saved = [.. body, .. SHA256.HashData(body)] };
        await using var master = LatticeDatabase.Create(provider.Options(supply ? PieceSchema.Schema : null));
        var error = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync().AsTask());
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
    }

    [Theory(Skip = Pending)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Records_from_the_supplied_schema_reach_the_same_write_refusal_on_create_and_reopen(bool reopen)
    {
        var schema = PieceSchema.Schema;
        var record = PieceSchema.RecordOf(schema.EntityTypes[0], 1, 3);
        var provider = new ControlledProvider { Saved = reopen ? await DurableCatalogTests.CatalogAsync(schema) : null };
        await using var master = await LatticeDatabase.OpenAsync(provider.Options(schema));
        var single = master.Set("Piece").InsertAsync(record);
        await Assert.ThrowsAsync<NotSupportedException>(() => single.AsTask());
        using var batch = master.CreateWriteBatch();
        batch.Insert(record);
        await Assert.ThrowsAsync<NotSupportedException>(() => batch.CommitAsync().AsTask());
    }

    [Fact(Skip = Pending)]
    public async Task Insufficient_local_memory_releases_the_store_for_a_master_with_enough_capacity()
    {
        var types = Enumerable.Range(1, 2_000).Select(id => $$"""
            { "Id": {{id}}, "Name": "Type{{id}}", "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" } ], "PrimaryKey": [1] }
            """);
        var schema = LatticeSchema.Compile($$"""{ "EntityTypes": [ {{string.Join(",", types)}} ] }""");
        var saved = await DurableCatalogTests.CatalogAsync(schema);
        var provider = new ControlledProvider { Saved = saved };
        var limited = new LatticeDatabaseOptions { PersistenceProvider = provider, MemoryLimit = 4 * 1024 * 1024 };
        var error = await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(limited).AsTask());
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
        var next = new ControlledProvider { Saved = saved };
        await using var master = await LatticeDatabase.OpenAsync(next.Options());
        Assert.Equal(schema.Fingerprint, master.Schema.Fingerprint);
    }

    private static LatticeSchema WideIndex()
    {
        var ids = Enumerable.Range(2, 252);
        var fields = ids.Select(id => $$"""{ "Id": {{id}}, "Name": "Tag{{id}}", "Type": "String" }""");
        return LatticeSchema.Compile($$"""
            { "EntityTypes": [ {
                "Id": 1, "Name": "Tagged", "Fields": [
                    { "Id": 1, "Name": "Id", "Type": "Int64" }, {{string.Join(",", fields)}} ],
                "PrimaryKey": [1],
                "Indexes": [ { "Id": 1, "Name": "ByTags", "Fields": [ {{string.Join(",", ids)}} ] } ]
            } ] }
            """);
    }
}
