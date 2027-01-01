using System.Diagnostics;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.Progress.Blobs;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;

// An attempt is ended by time without progress, not by its size: a write or a save of the base that a working
// connection carries for longer than PersistenceAttemptTimeout completes, and one the store stops taking ends within
// that timeout of its last progress (ILatticePersistenceSession.CommitAsync, reportProgress). The connection runs
// through a proxy that takes at most a given rate from the client, Transfer.BytesPerSecond unless a test says another.
// A test whose write is the transfer lifts the rate after it, so that the close saves the base without it.
public sealed class ProgressingTransferTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // What the end of an attempt may lag behind its bound, counted from its last progress. Generous, out of reach of a
    // loaded machine: the engine's tests state the exact point (Commits/AttemptProgressTests).
    private static readonly TimeSpan Lag = TimeSpan.FromSeconds(10);

    // The connect timeout of the provider's connection when the store stops taking a call. Npgsql connects again to send
    // its cancel request, twice with GSS encryption at Prefer, so that an attempt ends within the attempt timeout of its
    // last progress and twice this (LatticeDatabaseOptions.PersistenceAttemptTimeout).
    private const int ConnectSeconds = 2;

    // The entities of a write batch, each a part of what the batch carries.
    private const int Parts = 48;

    // A transfer that outlasts Npgsql's default Command Timeout of 30 s by more than half of it, at a rate low enough
    // that the batch stays small: 24 MiB at 512 KiB a second take 48 s.
    private const int SlowBytesPerSecond = 512 * 1024;
    private const int SlowBytes = 24 * 1024 * 1024;
    private static readonly TimeSpan SlowTransfer = TimeSpan.FromSeconds(SlowBytes / SlowBytesPerSecond);

    // What the send buffer of the system holds of a call at most when nothing limits it: the default of Linux.
    private const int SendBufferBytes = 4 * 1024 * 1024;

    // An image with such an end, which the proxy takes in 8 s at the rate of Transfer. The default attempt timeout
    // passes meanwhile, although the path carries 2.5 MiB in it.
    private const int TailBytes = SendBufferBytes + Transfer.LargeGroupBytes;

    // A rate at which 320 KiB outlast the default attempt timeout, less than Linux grants to a client that asks for
    // SendBufferBytes.
    private const int SlowestBytesPerSecond = 64 * 1024;

    // How often a save is tried whose path did not carry a statement in the default attempt timeout. The port of a container
    // of Docker on Windows stood still for longer than that now and then (Transfer.AttemptSeconds).
    private const int TriesOfASave = 5;

    [PostgreSqlFact]
    public async Task A_write_batch_whose_transfer_takes_three_attempt_timeouts_commits()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(new LatticePostgreSqlProvider(proxy.ConnectionString, "slow_batch")));
        var blobs = master.Set("Blob");
        var batch = master.CreateWriteBatch();
        for (var id = 1L; id <= Parts; id++)
        {
            batch.Insert(Blob(blobs, id, Transfer.ThreeTimeouts / Parts));
        }

        proxy.BytesPerSecond = Transfer.BytesPerSecond;
        var written = await batch.CommitAsync().AsTask().WaitAsync(Transfer.Bound);
        proxy.BytesPerSecond = null;

        Assert.True(written.Changed);
    }

    [PostgreSqlFact]
    public async Task A_single_value_whose_transfer_takes_three_attempt_timeouts_commits()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(new LatticePostgreSqlProvider(proxy.ConnectionString, "slow_value")));
        var blobs = master.Set("Blob");

        proxy.BytesPerSecond = Transfer.BytesPerSecond;
        var written = await blobs.InsertAsync(Blob(blobs, 1, Transfer.ThreeTimeouts)).AsTask().WaitAsync(Transfer.Bound);
        proxy.BytesPerSecond = null;

        Assert.True(written.Changed);
    }

    // A trigger refuses the first rows of the batch, as a full disk does, while the rest of it is still sent.
    [PostgreSqlFact]
    public async Task A_write_batch_the_store_refuses_early_in_a_transfer_of_three_attempt_timeouts_reports_Unavailable_and_the_master_stays_Ready()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(new LatticePostgreSqlProvider(proxy.ConnectionString, "slow_refused")));
        var blobs = master.Set("Blob");
        var batch = master.CreateWriteBatch();
        for (var id = 1L; id <= Parts; id++)
        {
            batch.Insert(Blob(blobs, id, Transfer.ThreeTimeouts / Parts));
        }

        var refusal = await StoreRefusal.OfAsync(database.ConnectionString, "slow_refused", "commit");
        proxy.BytesPerSecond = Transfer.BytesPerSecond;
        var refused = await Assert.ThrowsAsync<LatticeException>(() => batch.CommitAsync().AsTask().WaitAsync(Transfer.Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Null(blobs.Get(1L));

        proxy.BytesPerSecond = null;
        await refusal.LiftAsync();
        Assert.True((await blobs.InsertAsync(Blob(blobs, 1, 1)).AsTask().WaitAsync(TestWait.Bound)).Changed);
    }

    [PostgreSqlFact]
    public async Task A_base_image_whose_transfer_takes_three_attempt_timeouts_is_saved()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(new LatticePostgreSqlProvider(proxy.ConnectionString, "slow_base")));
        var blobs = master.Set("Blob");
        await blobs.InsertAsync(Blob(blobs, 1, Transfer.ThreeTimeouts));

        // The close saves what the base is missing; a save that fails leaves the base where it was.
        proxy.BytesPerSecond = Transfer.BytesPerSecond;
        await master.CloseAsync().AsTask().WaitAsync(Transfer.Bound);

        await ExpectBaseAsync("slow_base", Transfer.ThreeTimeouts);
    }

    // At the end of a transfer the store takes what the system still holds of it, while nothing more is sent. The provider
    // limits what that is; without its limit this fails on Linux, while Windows held about 0.5 MiB here.
    [PostgreSqlFact]
    public async Task A_base_image_is_saved_at_the_default_attempt_timeout_over_a_path_that_carries_a_statement_in_it()
    {
        await ExpectSavedAtDefaultAttemptAsync("base_tail", TailBytes, async master =>
        {
            var blobs = master.Set("Blob");
            await blobs.InsertAsync(Blob(blobs, 1, TailBytes));
        });
    }

    // A save sends the key of a root beside its image, which holds the key as well. The first key alone takes 12 s at this
    // rate, so its bytes have to be reported while they are sent: what the system and the proxy hold of a key hides a
    // silence of a few seconds. The four are sent in 8 s and make a large save only when their keys count.
    [PostgreSqlTheory]
    [InlineData("base_long_key", 1, 3 * 1024 * 1024)]
    [InlineData("base_long_keys", 4, 330 * 1024)]
    public async Task A_base_of_long_keys_is_saved_at_the_default_attempt_timeout_over_a_path_that_carries_a_statement_in_it(
        string store, int entities, int characters)
    {
        await ExpectSavedAtDefaultAttemptAsync(store, entities * characters, async master =>
        {
            var names = master.Set("Named");
            var batch = master.CreateWriteBatch();
            for (var id = 1; id <= entities; id++)
            {
                batch.Insert(Named(names, id, characters));
            }

            await batch.CommitAsync();
        });
    }

    // A store that has refused a batch and answers is not lost, however long it takes the rest of the batch. The
    // connection asks for a large send buffer, so that every system holds that rest for longer than the timeout.
    [PostgreSqlFact]
    public async Task A_large_write_batch_the_store_refuses_leaves_the_master_Ready_at_the_default_attempt_timeout_however_slow_the_path()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString) { SocketSendBufferSize = SendBufferBytes }.ConnectionString;
        await using var master = await LatticeDatabase.OpenAsync(Options(new LatticePostgreSqlProvider(connection, "refused_tail"), DefaultAttempt));
        var blobs = master.Set("Blob");
        var batch = master.CreateWriteBatch();
        for (var id = 1L; id <= Parts; id++)
        {
            batch.Insert(Blob(blobs, id, (Transfer.LargeGroupBytes + Transfer.Margin) / Parts));
        }

        var refusal = await StoreRefusal.OfAsync(database.ConnectionString, "refused_tail", "commit");
        proxy.BytesPerSecond = SlowestBytesPerSecond;
        var refused = await Assert.ThrowsAsync<LatticeException>(() => batch.CommitAsync().AsTask().WaitAsync(Transfer.Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        proxy.BytesPerSecond = null;
        await refusal.LiftAsync();
        Assert.True((await blobs.InsertAsync(Blob(blobs, 1, 1)).AsTask().WaitAsync(TestWait.Bound)).Changed);
    }

    [PostgreSqlFact]
    public async Task An_attempt_ends_within_the_attempt_timeout_of_its_last_progress_once_the_store_stops_receiving()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString) { Timeout = ConnectSeconds }.ConnectionString;
        var watched = new WatchedProvider(new LatticePostgreSqlProvider(connection, "stopped_store"), Transfer.LargeGroupBytes);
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
        Assert.True(sinceProgress <= Transfer.AttemptTimeout + 2 * TimeSpan.FromSeconds(ConnectSeconds) + Lag,
            $"The attempt ended {sinceProgress.TotalSeconds:F1} s after its last progress.");

        // What becomes of the write after the store takes it again is not this test's claim.
        await Eventually.EndsAsync(write);
    }

    // Npgsql's Command Timeout counts on the read of a command from when it is sent, and a group sent with one Sync
    // gets no byte back before its end. The connection string leaves it at its default; the attempt timeout is above
    // the whole transfer, so that only the command timeout can end the commit.
    [PostgreSqlFact]
    public async Task A_write_batch_whose_transfer_takes_longer_than_the_default_Command_Timeout_of_Npgsql_commits()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await using var master = await LatticeDatabase.OpenAsync(Options(new LatticePostgreSqlProvider(proxy.ConnectionString, "command_timeout"),
            attempt: 2 * SlowTransfer));
        var blobs = master.Set("Blob");
        var batch = master.CreateWriteBatch();
        for (var id = 1L; id <= Parts; id++)
        {
            batch.Insert(Blob(blobs, id, SlowBytes / Parts));
        }

        proxy.BytesPerSecond = SlowBytesPerSecond;
        var written = await batch.CommitAsync().AsTask().WaitAsync(Transfer.Bound);
        proxy.BytesPerSecond = null;

        Assert.True(written.Changed);
    }

    // The close saves the one write at the default attempt timeout, over a path that carries a statement in it. A path that
    // stood still did not, and says nothing of the provider: the next close saves what the base is missing.
    private async Task ExpectSavedAtDefaultAttemptAsync(string store, int bytes, Func<ILatticeDatabase, Task> writeAsync)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        for (var attempt = 1; ; attempt++)
        {
            var watched = new WatchedProvider(new LatticePostgreSqlProvider(proxy.ConnectionString, store), largerThan: 0);

            // The open of a later try reads the whole write back, over the path that has just stood still.
            await using var master = await LatticeDatabase.OpenAsync(Options(watched, DefaultAttempt, open: Transfer.Bound));
            if (attempt == 1)
            {
                await writeAsync(master);
            }

            proxy.BytesPerSecond = Transfer.BytesPerSecond;
            await master.CloseAsync().AsTask().WaitAsync(Transfer.Bound);
            proxy.BytesPerSecond = null;

            // What a close calls last is the move of the base, or the save that failed before it. One that finds nothing to
            // save calls neither: the move before it had come through, and only its reply was lost. A save that the close gave up
            // at the end of its attempt returns later.
            var last = watched.Last;
            await (last?.Ended ?? Task.CompletedTask).WaitAsync(Transfer.Bound);
            if (last is not { Failure: { } failure })
            {
                break;
            }

            var (began, silence) = last.LongestSilence;
            var carried = proxy.ForwardedWithin(began, DefaultAttempt);
            var pathStood = silence >= DefaultAttempt && carried < Transfer.LargeGroupBytes;
            Assert.True(pathStood && attempt < TriesOfASave,
                $"The save of close {attempt} failed after a silence of {silence.TotalSeconds:F1} s, in which the path carried {carried} bytes within the attempt timeout: {failure}");
            TestContext.Current.TestOutputHelper?.WriteLine($"The path stood still in close {attempt} of {store}: {carried} bytes in {silence.TotalSeconds:F1} s.");
        }

        await ExpectBaseAsync(store, bytes);
    }

    // The close has saved the one write of the store, whose values take the bytes given.
    private async Task ExpectBaseAsync(string store, int bytes)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync(TestContext.Current.CancellationToken));
        await using var command = new NpgsqlCommand(
            $"SELECT (SELECT sequence FROM {store}.base_position)::bigint, (SELECT coalesce(sum(length(data)), 0) FROM {store}.base)::bigint",
            connection);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.True(reader.GetInt64(1) >= bytes, $"The base holds {reader.GetInt64(1)} bytes.");
    }
}
