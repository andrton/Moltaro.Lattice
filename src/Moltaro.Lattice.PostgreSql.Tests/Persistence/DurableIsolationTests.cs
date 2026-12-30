using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Positions;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Persistence;

public sealed class DurableIsolationTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    [PostgreSqlFact]
    public async Task The_same_key_has_independent_histories_receipts_and_journals_even_after_one_store_is_removed()
    {
        var east = database.Provider("east");
        var west = database.Provider("west");
        var schema = DurableSchema.Compile();
        LatticeWriteResult first;
        LatticeWriteResult second;
        LatticeWriteResult replacement;
        await using (var a = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = east, Schema = schema }))
        await using (var b = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = west, Schema = schema }))
        {
            Assert.NotEqual(a.Position, b.Position);
            first = await a.Set("Item").InsertAsync(Item(a, 10));
            second = await b.Set("Item").InsertAsync(Item(b, 20));
            Assert.Equal(1ul, PositionSequence.Of(first.Position));
            Assert.Equal(1ul, PositionSequence.Of(second.Position));
            Assert.NotEqual(first.Position, second.Position);
            replacement = await b.Set("Item").UpsertAsync(Item(b, 21));
            Assert.Equal(2ul, PositionSequence.Of(replacement.Position));
        }

        await CheckDirectoryAsync(east, first, 10, first.Position, 10, second.OperationId);
        await CheckDirectoryAsync(west, second, 20, replacement.Position, 21, first.OperationId);
        await CheckStoreAsync(east, [first], second.OperationId);
        await CheckStoreAsync(west, [second, replacement], first.OperationId);

        // The fixture owns this physical database. Remove only the east store.
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var remove = new NpgsqlCommand("DROP SCHEMA east CASCADE", connection);
        await remove.ExecuteNonQueryAsync();
        await CheckDirectoryAsync(west, second, 20, replacement.Position, 21, first.OperationId);
    }

    private static LatticeRecord Item(ILatticeDatabase database, int quantity) => new(database.Set("Item").EntityType)
    {
        ["Warehouse"] = 1,
        ["Product"] = 2,
        ["Quantity"] = quantity,
    };

    private static async Task CheckDirectoryAsync(
        ILatticePersistenceProvider provider, LatticeWriteResult original, int submitted,
        LatticePosition position, int current, LatticeOperationId foreign)
    {
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions { DatabaseName = TestOptions.DatabaseName, PersistenceProvider = provider });
        Assert.Equal(position, master.Position);
        var items = master.Set("Item");
        var status = await master.GetOperationStatusAsync(original.OperationId);
        Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
        Assert.Equal(original, status.Result);
        var repeat = await items.InsertAsync(Item(master, submitted), original.OperationId);
        Assert.Equal(original, repeat);

        var lookup = await Assert.ThrowsAsync<LatticeException>(() => master.GetOperationStatusAsync(foreign).AsTask());
        Assert.Equal(LatticeErrorEnum.HistoryMismatch, lookup.Error);
        var write = await Assert.ThrowsAsync<LatticeException>(() =>
            items.UpsertAsync(Item(master, 99), foreign).AsTask());
        Assert.Equal(LatticeErrorEnum.HistoryMismatch, write.Error);
        Assert.Equal(position, master.Position);
        Assert.Equal(current, items.Get(PrimaryKey.Create(1, 2))!.Get<int>("Quantity"));
    }

    private static Task CheckStoreAsync(
        ILatticePersistenceProvider provider, LatticeWriteResult[] writes, LatticeOperationId foreign) =>
        ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal((ulong)writes.Length, session.HeadAtOpen.Sequence);
            Assert.Equal(1L, session.HeadAtOpen.LastRootId);
            Assert.Null(await session.FindReceiptAsync(foreign, token));
            foreach (var write in writes)
            {
                var receipt = await session.FindReceiptAsync(write.OperationId, token);
                Assert.True(receipt.HasValue);
                Assert.Equal(LatticeOperationStateEnum.Committed, receipt.Value.State);
                Assert.Equal(PositionSequence.Of(write.Position), receipt.Value.Sequence);
            }

            var ids = new List<LatticeOperationId>();
            await foreach (var entry in session.ReadJournalAsync(0, session.HeadAtOpen.Sequence, token))
            {
                ids.Add(entry.OperationId);
                Assert.Equal((ulong)ids.Count, entry.Sequence);
            }

            Assert.Equal(writes.Select(write => write.OperationId), ids);
        });
}
