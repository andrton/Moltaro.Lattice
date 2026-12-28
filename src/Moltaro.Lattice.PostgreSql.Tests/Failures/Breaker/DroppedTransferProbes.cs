using Moltaro.Lattice.Access;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Breaker;

// The connection of the store ends at a point of a large transfer: early in it, in its middle and just before its end.
// The master takes its store back, settles the group by its identity and sends it again when it did not commit
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends"): the write succeeds, stored whole and
// once. When the reply to COMMIT is lost and the store stays away, the write says that its outcome is unknown. A save of
// the base that is cut costs nothing but the replay of the journal.
public sealed class DroppedTransferProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const int Bytes = 4 * Transfer.LargeGroupBytes;

    // The recovery wait of a master whose store does not come back.
    private static readonly TimeSpan Away = TimeSpan.FromSeconds(10);

    public static TheoryData<string, int, int> Cuts => new()
    {
        { "batch_early", 32, 64 * 1024 },
        { "batch_middle", 32, Bytes / 2 },
        { "batch_end", 32, Bytes - Transfer.Margin },
        { "value_early", 1, 64 * 1024 },
        { "value_middle", 1, Bytes / 2 },
        { "value_end", 1, Bytes - Transfer.Margin },
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Cuts))]
    public async Task A_large_write_whose_connection_ends_during_its_transfer_commits_once(string store, int parts, int after)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using (var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, store)))
        {
            var before = proxy.Forwarded;
            proxy.BytesPerSecond = 4L * Bytes;
            var write = WriteAsync(master, parts);
            await Eventually.HoldsAsync(() => write.IsCompleted || proxy.Forwarded - before >= after, "The transfer did not go on.");
            Assert.False(write.IsCompleted, "The write completed before the cut.");
            proxy.Cut();
            proxy.BytesPerSecond = null;
            proxy.Restore();
            await write.WaitAsync(Transfer.Bound);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        }

        await ExpectStoredAsync(store, parts);
    }

    [PostgreSqlTheory]
    [InlineData("reply_batch", 32)]
    [InlineData("reply_value", 1)]
    public async Task A_large_write_whose_reply_is_lost_and_whose_store_stays_out_of_reach_reports_IndeterminateOutcome_and_is_stored_once(string store, int parts)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using (var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, store, Away)))
        {
            proxy.DropReplies();
            var write = WriteAsync(master, parts);
            await Eventually.HoldsAsync(async _ => await CountAsync($"{store}.receipts") == 1, "The write did not commit.");

            // The server stays out of reach until the recovery wait has passed, so the outcome stays unknown.
            proxy.Cut();
            var ended = await Record.ExceptionAsync(() => write.WaitAsync(TestWait.Bound));
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(ended).Error);
        }

        await ExpectStoredAsync(store, parts);
    }

    [PostgreSqlFact]
    public async Task A_save_of_the_base_whose_connection_ends_during_a_large_image_loses_nothing()
    {
        const string Store = "cut_base";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var master = await LatticeDatabase.OpenAsync(Options(proxy.ConnectionString, Store));
        await WriteAsync(master, 1);
        var before = proxy.Forwarded;
        proxy.BytesPerSecond = 4L * Bytes;
        var close = master.CloseAsync().AsTask();
        await Eventually.HoldsAsync(() => close.IsCompleted || proxy.Forwarded - before >= Bytes / 2, "The save did not go on.");
        Assert.False(close.IsCompleted, "The close ended before the cut.");
        proxy.Cut();

        // The close may report that it could not release the store, which it no longer reaches.
        var ended = await Record.ExceptionAsync(() => close.WaitAsync(TestWait.Bound));
        Assert.False(ended is TimeoutException, "The close did not end.");

        Assert.Equal(0, await CountAsync($"{Store}.base"));
        await ExpectStoredAsync(Store, 1);
    }

    private async Task ExpectStoredAsync(string store, int parts)
    {
        Assert.Equal(1, await CountAsync($"{store}.receipts"));
        await using var reopened = await LatticeDatabase.OpenAsync(Options(database.ConnectionString, store));
        var blobs = reopened.Set("Blob");
        Assert.Equal(parts, blobs.Enumerate().Count());
        for (var id = 1L; id <= parts; id++)
        {
            Assert.True(Data(id, parts).AsSpan().SequenceEqual(blobs.Get(id)!.Get<byte[]>("Data")), $"The stored value {id} differs.");
        }
    }

    private static async Task WriteAsync(ILatticeDatabase master, int parts)
    {
        var blobs = master.Set("Blob");
        var batch = master.CreateWriteBatch();
        for (var id = 1L; id <= parts; id++)
        {
            batch.Insert(new LatticeRecord(blobs.EntityType) { ["Id"] = id, ["Data"] = Data(id, parts) });
        }

        await batch.CommitAsync();
    }

    private static byte[] Data(long id, int parts)
    {
        var data = new byte[Bytes / parts];
        new Random((int)id).NextBytes(data);
        return data;
    }

    private async Task<long> CountAsync(string table)
    {
        await using var connection = new Npgsql.NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var count = new Npgsql.NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
        return (long)(await count.ExecuteScalarAsync())!;
    }

    // A store that comes back has the bound of the tests for it: a slow path takes long to answer again, and to end the
    // connection that was cut, which holds the store until then. An open reads the whole write back over the same path.
    private static LatticeDatabaseOptions Options(string connectionString, string store, TimeSpan? recovery = null) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceProvider = new LatticePostgreSqlProvider(connectionString, store),
        Schema = LatticeSchema.Compile("""
            {
              "SchemaVersion": 1,
              "EntityTypes": [
                {
                  "Id": 1, "Name": "Blob",
                  "Fields": [ { "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Data", "Type": "Binary" } ],
                  "PrimaryKey": [1]
                }
              ]
            }
            """),
        PersistenceRecoveryTimeout = recovery ?? TestWait.Bound,
        OpenTimeout = Transfer.Bound,
        LeadershipCheckInterval = TimeSpan.FromDays(1),
        CheckpointAge = TimeSpan.FromDays(1),
    };
}
