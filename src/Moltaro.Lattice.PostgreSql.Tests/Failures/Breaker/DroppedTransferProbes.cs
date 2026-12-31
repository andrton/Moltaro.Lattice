using Moltaro.Lattice.Access;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Breaker;

// The connection of the store ends at a point of a large transfer: early in it, in its middle and just before its end.
// The master takes its store back, settles the group by its identity and sends it again when it did not commit
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends"): the write succeeds, stored whole and
// once. When the reply to COMMIT is lost and the store stays away, the write says that its outcome is unknown. A save of
// the base that is cut costs nothing but the replay of the journal.
public sealed class DroppedTransferProbes(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const int Bytes = 4 * Transfer.LargeGroupBytes;

    // The connect timeout of the master whose close is cut.
    private const int ConnectSeconds = 3;

    // The recovery wait of a master whose store does not come back.
    private static readonly TimeSpan Away = TimeSpan.FromSeconds(10);

    // The release of a store at the close; an open of a new one has as long.
    private static readonly TimeSpan Release = new LatticeDatabaseOptions().OpenTimeout;

    // The longest close of a master whose store is cut (docs/design/milestone-1-engine-contract.md, "How the bounds of one
    // durable write combine"): an attempt of the save and the release of the store, each with twice the connect timeout for
    // the end of its call. 10 s more for what the save sends before the cut.
    private static readonly TimeSpan EndOfClose = Blobs.DefaultAttempt + Release + (4 * TimeSpan.FromSeconds(ConnectSeconds)) +
        TimeSpan.FromSeconds(10);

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
            var cut = false;
            proxy.AtByte(after, () =>
            {
                Volatile.Write(ref cut, true);
                proxy.Cut();
                proxy.Restore();
            });
            await WriteAsync(master, parts).WaitAsync(Transfer.Bound);
            Assert.True(Volatile.Read(ref cut), "The write completed before the cut.");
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
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString) { Timeout = ConnectSeconds }.ConnectionString;
        var calls = new WatchedProvider(new LatticePostgreSqlProvider(connection, Store), Transfer.LargeGroupBytes);
        var master = await LatticeDatabase.OpenAsync(Options(calls, open: Release));
        await WriteAsync(master, 1);
        var written = calls.Calls;
        var before = proxy.Forwarded;
        var cut = false;
        proxy.AtByte(Bytes / 2, () =>
        {
            Volatile.Write(ref cut, true);
            proxy.Cut();
        });

        // The close may report that it could not release the store, which it no longer reaches.
        var ended = await Record.ExceptionAsync(() => master.CloseAsync().AsTask().WaitAsync(EndOfClose));
        Assert.False(ended is TimeoutException, $"The close did not end within {EndOfClose}. {StepOfClose(calls, written)} The connection was " +
            $"{(Volatile.Read(ref cut) ? "cut" : "not cut")}; the proxy took {proxy.Forwarded - before} bytes and has {proxy.Connections} connections.");
        Assert.True(Volatile.Read(ref cut), $"The close ended before the cut, with {ended?.ToString() ?? "success"}.");

        Assert.Equal(0, await CountAsync($"{Store}.base"));
        await ExpectStoredAsync(Store, 1);
    }

    // The only large call of the close is its save of the base.
    private static string StepOfClose(WatchedProvider calls, int before)
    {
        if (calls.Calls == before)
        {
            return "It has not begun its save of the base.";
        }

        var save = calls.Last!;
        return save.Ended.IsCompleted
            ? $"Its save of the base has ended, with {save.Failure?.Message ?? "success"}, and what follows it has not."
            : $"Its save of the base has not returned, after {save.Reports} reports of progress.";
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
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var count = new Npgsql.NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
        return (long)(await count.ExecuteScalarAsync())!;
    }

    // A store that comes back has the bound of the tests for it: a slow path takes long to answer again, and to end the
    // connection that was cut, which holds the store until then. An open reads the whole write back over the same path.
    private static LatticeDatabaseOptions Options(string connectionString, string store, TimeSpan? recovery = null) =>
        Options(new LatticePostgreSqlProvider(connectionString, store), recovery);

    private static LatticeDatabaseOptions Options(ILatticePersistenceProvider provider, TimeSpan? recovery = null, TimeSpan? open = null) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceProvider = provider,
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
        OpenTimeout = open ?? Transfer.Bound,
        LeadershipCheckInterval = TimeSpan.FromDays(1),
        CheckpointAge = TimeSpan.FromDays(1),
    };
}
