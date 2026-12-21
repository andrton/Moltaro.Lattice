using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Concurrency;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// An attempt is ended by time without progress, not by its size: a write or a save of the base that a working
// connection carries for longer than PersistenceAttemptTimeout completes, and one the store stops taking ends within
// that timeout of its last progress (ILatticePersistenceSession.CommitAsync, reportProgress). The connection runs
// through a proxy that takes at most Transfer.BytesPerSecond from the client.
public sealed class ProgressingTransferTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // What the end of an attempt may lag behind its timeout, counted from its last progress: the timer of the
    // deadline, the thread that runs it and the end of the provider's call on a loaded machine. A cancel request
    // that waits for its new connection is not in it: new connections get no answer while the store has stopped.
    private static readonly TimeSpan Lag = TimeSpan.FromSeconds(1);

    // The entities of the write batch, each a part of three attempt timeouts.
    private const int Parts = 48;

    [PostgreSqlFact(Skip = NotBuiltYet.Reason)]
    public async Task A_write_batch_whose_transfer_takes_three_attempt_timeouts_commits()
    {
        await using var proxy = new StallingProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(new LatticePostgreSqlProvider(proxy.ConnectionString, "slow_batch")));
        var blobs = master.Set("Blob");
        var batch = master.CreateWriteBatch();
        for (var id = 1L; id <= Parts; id++)
        {
            batch.Insert(Blob(blobs, id, Transfer.ThreeTimeouts / Parts));
        }

        proxy.BytesPerSecond = Transfer.BytesPerSecond;
        var written = await batch.CommitAsync().AsTask().WaitAsync(TestWait.Bound);

        Assert.True(written.Changed);
    }

    [PostgreSqlFact(Skip = NotBuiltYet.Reason)]
    public async Task A_single_value_whose_transfer_takes_three_attempt_timeouts_commits()
    {
        await using var proxy = new StallingProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(new LatticePostgreSqlProvider(proxy.ConnectionString, "slow_value")));
        var blobs = master.Set("Blob");

        proxy.BytesPerSecond = Transfer.BytesPerSecond;
        var written = await blobs.InsertAsync(Blob(blobs, 1, Transfer.ThreeTimeouts)).AsTask().WaitAsync(TestWait.Bound);

        Assert.True(written.Changed);
    }

    [PostgreSqlFact(Skip = NotBuiltYet.Reason)]
    public async Task A_base_image_whose_transfer_takes_three_attempt_timeouts_is_saved()
    {
        await using var proxy = new StallingProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(new LatticePostgreSqlProvider(proxy.ConnectionString, "slow_base")));
        var blobs = master.Set("Blob");
        await blobs.InsertAsync(Blob(blobs, 1, Transfer.ThreeTimeouts));

        // The close saves what the base is missing; a save that fails leaves the base where it was.
        proxy.BytesPerSecond = Transfer.BytesPerSecond;
        await master.CloseAsync().AsTask().WaitAsync(TestWait.Bound);

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT (SELECT sequence FROM slow_base.base_position)::bigint, (SELECT coalesce(sum(length(data)), 0) FROM slow_base.base)::bigint",
            connection);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.True(reader.GetInt64(1) >= Transfer.ThreeTimeouts, $"The base holds {reader.GetInt64(1)} bytes.");
    }

    [PostgreSqlFact(Skip = NotBuiltYet.Reason)]
    public async Task An_attempt_ends_within_the_attempt_timeout_of_its_last_progress_once_the_store_stops_receiving()
    {
        await using var proxy = new StallingProxy(database.ConnectionString);
        var watched = new WatchedProvider(new LatticePostgreSqlProvider(proxy.ConnectionString, "stopped_store"), PostgreSqlSession.GroupBytes);
        await using var master = await LatticeDatabase.OpenAsync(Options(watched));
        var blobs = master.Set("Blob");

        proxy.BytesPerSecond = Transfer.BytesPerSecond;
        var before = proxy.Forwarded;
        var write = blobs.InsertAsync(Blob(blobs, 1, Transfer.ThreeTimeouts)).AsTask();
        var call = await watched.First.WaitAsync(TestWait.Bound);

        // Two attempt timeouts into the transfer, the store stops taking it and new connections get no answer.
        long stopped;
        try
        {
            await Eventually.HoldsAsync(
                () => call.Ended.IsCompleted || proxy.Forwarded - before >= 2 * Transfer.AttemptSeconds * Transfer.BytesPerSecond,
                "The transfer did not go on.");
            proxy.StopReceiving();
            stopped = Stopwatch.GetTimestamp();
            await call.Ended.WaitAsync(TestWait.Bound);
        }
        finally
        {
            proxy.BytesPerSecond = null;
            proxy.Restore();
        }

        Assert.True(call.EndedAt > stopped,
            $"The attempt ended {Stopwatch.GetElapsedTime(call.Began, call.EndedAt).TotalSeconds:F1} s after it began, while the store still took it.");
        Assert.True(call.Reports > 0, "The session reported no progress.");
        var sinceProgress = Stopwatch.GetElapsedTime(call.LastProgress, call.EndedAt);
        Assert.True(sinceProgress <= Transfer.AttemptTimeout + Lag,
            $"The attempt ended {sinceProgress.TotalSeconds:F1} s after its last progress.");

        // What becomes of the write after the store takes it again is not this test's claim.
        await Record.ExceptionAsync(() => write.WaitAsync(TestWait.Bound));
    }

    // Npgsql's Command Timeout counts on the read of a command from when it is sent, and a group sent with one Sync
    // gets no byte back before its end.
    [PostgreSqlFact(Skip = NotBuiltYet.Reason)]
    public async Task A_write_batch_commits_while_its_transfer_takes_longer_than_the_Command_Timeout_of_the_connection()
    {
        await using var proxy = new StallingProxy(database.ConnectionString);
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString) { CommandTimeout = Transfer.AttemptSeconds }.ConnectionString;
        await using var master = await LatticeDatabase.OpenAsync(Options(new LatticePostgreSqlProvider(connection, "command_timeout"),
            attempt: TimeSpan.FromSeconds(10 * Transfer.AttemptSeconds)));
        var blobs = master.Set("Blob");
        var batch = master.CreateWriteBatch();
        for (var id = 1L; id <= Parts; id++)
        {
            batch.Insert(Blob(blobs, id, Transfer.ThreeTimeouts / Parts));
        }

        proxy.BytesPerSecond = Transfer.BytesPerSecond;
        var written = await batch.CommitAsync().AsTask().WaitAsync(TestWait.Bound);

        Assert.True(written.Changed);
    }

    private static LatticeDatabaseOptions Options(ILatticePersistenceProvider provider, TimeSpan? attempt = null) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceProvider = provider,
        Schema = BlobSchema(),
        PersistenceAttemptTimeout = attempt ?? Transfer.AttemptTimeout,
        LeadershipCheckInterval = TimeSpan.FromDays(1),

        // No checkpoint starts before the close.
        CheckpointAge = TimeSpan.FromDays(1),
    };

    // An entity whose value takes the bytes given, which no layer can compress.
    private static LatticeRecord Blob(ILatticeSet blobs, long id, int bytes)
    {
        var data = new byte[bytes];
        new Random((int)id).NextBytes(data);
        return new(blobs.EntityType) { ["Id"] = id, ["Data"] = data };
    }

    private static LatticeSchema BlobSchema() => LatticeSchema.Compile("""
        {
          "SchemaVersion": 1,
          "EntityTypes": [
            {
              "Id": 1, "Name": "Blob",
              "Fields": [
                { "Id": 1, "Name": "Id", "Type": "Int64" },
                { "Id": 2, "Name": "Data", "Type": "Binary" }
              ],
              "PrimaryKey": [1]
            }
          ]
        }
        """);
}
