using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Opening;

public sealed class DurableCatalogTests
{
    private const int IdentityOffset = 4;
    private const int HistoryOffset = IdentityOffset + 16;
    internal const int SchemaOffset = DurableNaming.NameOffset + DatabaseNames.FieldSize;
    private const int Digest = SHA256.HashSizeInBytes;

    [Fact]
    public async Task Reopening_announces_the_database_identity_and_history_saved_in_the_catalog()
    {
        var saved = await CatalogAsync(PieceSchema.Schema);
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = new ControlledProvider { Saved = saved },
            ListenUri = MasterAndChild.Loopback,
        }, new EngineTestInputs());
        await master.OpenAsync();

        var handshake = await Handshake.RecordAsync(master);
        Assert.Equal(new Guid(saved.AsSpan(IdentityOffset, 16), bigEndian: true), handshake.Master.DatabaseId);
        Assert.Equal(BinaryPrimitives.ReadUInt64LittleEndian(saved.AsSpan(HistoryOffset)), handshake.Master.History);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Only_open_with_a_schema_supplies_a_candidate_and_the_saved_history_wins()
    {
        var first = new ControlledProvider();
        await using var master = LatticeDatabase.Create(first.Options(PieceSchema.Schema));
        Assert.Equal(0, first.OpenCalls);
        Assert.Equal(LatticeDatabaseStateEnum.Created, master.State);
        await master.OpenAsync();
        Assert.Equal(1, first.OpenCalls);
        var catalog = Assert.IsType<byte[]>(first.Candidate);
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(catalog));
        Assert.NotEqual(Guid.Empty, new Guid(catalog.AsSpan(IdentityOffset, 16), bigEndian: true));
        var history = BinaryPrimitives.ReadUInt64LittleEndian(catalog.AsSpan(HistoryOffset));
        Assert.NotEqual(0UL, history);
        Assert.Equal(DatabaseNames.Field(TestOptions.DatabaseName), DurableNaming.NameFieldOf(catalog));
        Assert.Equal(new LatticePosition(history, 0), master.Position);
        using var saved = new MemoryStream();
        master.Schema.Save(saved);
        Assert.Equal(saved.ToArray(), catalog[SchemaOffset..^Digest]);
        Assert.Equal(SHA256.HashData(catalog[..^Digest]), catalog[^Digest..]);
        await master.CloseAsync();

        foreach (var schema in new[] { null, PieceSchema.Schema })
        {
            var next = new ControlledProvider { Saved = catalog };
            await using var reopened = await LatticeDatabase.OpenAsync(next.Options(schema));
            Assert.Equal(schema is null, next.Candidate is null);
            Assert.Equal(new LatticePosition(history, 0), reopened.Position);
            Assert.Equal(PieceSchema.Schema.Fingerprint, reopened.Schema.Fingerprint);
        }
    }

    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData("rename", 1)]
    [InlineData("Note", 2)]
    public async Task Equal_layout_does_not_authorize_a_different_catalog(string name, int version)
    {
        var original = Schema("Note", 1);
        var changed = Schema(name, version);
        Assert.Equal(original.Fingerprint, changed.Fingerprint);
        var provider = new ControlledProvider { Saved = await CatalogAsync(original) };
        var failure = await Assert.ThrowsAsync<LatticeException>(() =>
            LatticeDatabase.OpenAsync(provider.Options(changed)).AsTask());
        Assert.Equal(LatticeErrorEnum.InvalidSchema, failure.Error);
        Assert.True(provider.Released);
        Assert.Equal(0, provider.CloseCalls);

        static LatticeSchema Schema(string name, int version) => LatticeSchema.Compile($$"""
            { "SchemaVersion": {{version}}, "EntityTypes": [
              { "Id": 1, "Name": "{{name}}", "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" } ], "PrimaryKey": [1] }
            ] }
            """);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task Every_byte_is_protected_and_a_valid_digest_cannot_hide_invalid_metadata()
    {
        var catalog = await CatalogAsync(PieceSchema.Schema);
        for (var index = 0; index < catalog.Length; index++)
        {
            var damaged = catalog.ToArray();
            damaged[index] ^= 1;
            await RefusedAsync(damaged);
        }

        await RefusedAsync([]);
        await RefusedAsync(catalog[..(SchemaOffset + Digest - 1)]);
        await RefusedAsync(catalog[..^1]);
        await RefusedAsync([.. catalog, 0]);
        await RefusedAsync(Seal([.. catalog[..^Digest], 0]));
        await RefusedAsync(Seal(catalog[..SchemaOffset]));

        var body = catalog[..^Digest];
        body[0]++;
        await RefusedAsync(Seal(body));
        body = catalog[..^Digest];
        body.AsSpan(IdentityOffset, 16).Clear();
        await RefusedAsync(Seal(body));
        body = catalog[..^Digest];
        body.AsSpan(HistoryOffset, 8).Clear();
        await RefusedAsync(Seal(body));
        body = catalog[..^Digest];
        body[SchemaOffset] ^= 1;
        await RefusedAsync(Seal(body));

        static byte[] Seal(byte[] bytes) => [.. bytes, .. SHA256.HashData(bytes)];

        static async Task RefusedAsync(byte[] damaged)
        {
            var provider = new ControlledProvider { Saved = damaged };
            await using var database = LatticeDatabase.Create(provider.Options(PieceSchema.Schema));
            var failure = await Assert.ThrowsAsync<LatticeException>(() => database.OpenAsync().AsTask());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.Equal(LatticeDatabaseStateEnum.Closed, database.State);
            Assert.True(provider.Released);
            Assert.Equal(0, provider.CloseCalls);
        }
    }

    // A catalog of version 1 has no name: the saved schema follows the history.
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task A_catalog_of_version_1_is_unreadable()
    {
        var catalog = await CatalogAsync(PieceSchema.Schema);
        byte[] body = [1, 0, 0, 0, .. catalog[IdentityOffset..DurableNaming.NameOffset], .. catalog[SchemaOffset..^Digest]];
        var provider = new ControlledProvider { Saved = [.. body, .. SHA256.HashData(body)] };
        await using var database = LatticeDatabase.Create(provider.Options(PieceSchema.Schema));
        var failure = await Assert.ThrowsAsync<LatticeException>(() => database.OpenAsync().AsTask());
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, database.State);
        Assert.True(provider.Released);
        Assert.Equal(0, provider.CloseCalls);
    }

    internal static async Task<byte[]> CatalogAsync(LatticeSchema schema)
    {
        var provider = new ControlledProvider();
        await using var database = await LatticeDatabase.OpenAsync(provider.Options(schema));
        return provider.Catalog.ToArray();
    }
}
