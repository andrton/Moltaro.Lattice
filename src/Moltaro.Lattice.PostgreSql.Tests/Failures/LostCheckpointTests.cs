using System.Buffers;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;
using static Moltaro.Lattice.PostgreSql.Tests.Failures.FailureMaster;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A store that failed over to a standby that lacks a transaction of the base its master saw confirmed, a save, a move or a
// new partition of the journal, and may hold every commit (docs/design/checkpoint-and-load.md, "Base in PostgreSQL"). No
// write is lost, and none may be by what the master saves after: it stops, and the next open holds them all.
public sealed class LostCheckpointTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    // The sequences of one partition of the journal. The commit that reaches the half of the last one has the next created.
    private const ulong Span = 1UL << 18;

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_master_whose_store_lost_only_its_checkpoint_faults_at_its_next_write_or_check_and_the_next_open_holds_every_confirmed_write(
        bool writing)
    {
        var store = writing ? "lost_checkpoint_write" : "lost_checkpoint_idle";
        await using var standby = new Standby(database.ConnectionString, store);
        await using (var master = await OpenAsync(standby.ConnectionString, store, writing ? TimeSpan.FromDays(1) : TimeSpan.FromMilliseconds(200)))
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            await standby.KeepAsync();
            await master.CheckpointAsync(TestContext.Current.CancellationToken);
            await standby.FailOverAsync();

            if (writing)
            {
                await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(Item(items, 2, 2)).AsTask());
            }

            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The master did not fault.");
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 1 }, await StoredAsync(database.ConnectionString, store));
    }

    // A write commits beside a checkpoint, before its move, so a standby can hold the write and lack the move. The next
    // checkpoint, or the close, has that write to save and comes to the store before any write or check does.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_checkpoint_or_a_close_that_comes_first_to_a_store_without_the_last_checkpoint_leaves_it_as_it_is(bool closing)
    {
        var store = $"met_by_{(closing ? "close" : "checkpoint")}";
        await using var standby = new Standby(database.ConnectionString, store);
        Func<Task>? beside = null;
        var master = await OpenAsync(standby.ConnectionString, store, TimeSpan.FromDays(1), () => Interlocked.Exchange(ref beside, null)?.Invoke());
        try
        {
            var items = master.Set("Item");
            await items.InsertAsync(Item(items, 1, 1));
            await master.CheckpointAsync(TestContext.Current.CancellationToken);
            await items.UpsertAsync(Item(items, 1, 2));
            await items.InsertAsync(Item(items, 2, 2));
            beside = async () =>
            {
                await items.InsertAsync(Item(items, 3, 3));
                await standby.KeepAsync();
            };
            await master.CheckpointAsync(TestContext.Current.CancellationToken);
            await standby.FailOverAsync();

            // It meets the connection that ended; what comes after it opens another.
            await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync(TestContext.Current.CancellationToken));

            if (!closing)
            {
                var refused = await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync(TestContext.Current.CancellationToken));
                Assert.Equal(LatticeErrorEnum.LeadershipLost, refused.Error);
            }
        }
        finally
        {
            // The close reports the lost connection.
            await Record.ExceptionAsync(() => master.CloseAsync().AsTask());
        }

        Assert.Equal(new Dictionary<int, int> { [1] = 2, [2] = 2, [3] = 3 }, await StoredAsync(database.ConnectionString, store));
    }

    [PostgreSqlTheory]
    [InlineData("commit")]
    [InlineData("save")]
    [InlineData("move")]
    public async Task A_session_whose_store_lost_what_it_saw_confirmed_can_neither_change_the_base_nor_take_its_leadership_back(string lost)
    {
        var store = $"lost_{lost}";
        await using var standby = new Standby(database.ConnectionString, store);
        await ProviderLosses.LostTransactionAsync(new LatticePostgreSqlProvider(standby.ConnectionString, store), lost, standby.KeepAsync, async session =>
        {
            await standby.FailOverAsync();
            await MeetEndedConnectionAsync(session);
        });
    }

    // The session would believe in the partition for as long as it lives, and refuse every write that reaches it.
    [PostgreSqlFact]
    public async Task A_session_whose_store_lost_a_new_partition_can_neither_change_the_base_nor_take_its_leadership_back_and_the_next_open_makes_it_again()
    {
        const string store = "lost_partition";
        await using var standby = new Standby(database.ConnectionString, store);
        var provider = new LatticePostgreSqlProvider(standby.ConnectionString, store);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
            await session.CommitAsync(0, 0, new byte[] { 1 }, default, ProgressReports.Ignored, token), create: true);
        await RunAsync($"UPDATE {store}.control SET sequence = {(Span / 2) - 1}");
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.SaveBaseAsync(default, _root, ProgressReports.Ignored, token);
            await standby.KeepAsync();
            await session.CommitAsync((Span / 2) - 1, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token);
            await Eventually.HoldsAsync(async _ => await PartitionsAsync(store) == 2, "The next partition was not created.");

            // It waits until the creation in the background has its reply.
            await ReadJournalAsync(session, Span / 2, token);

            // The standby received the commit and not the creation after it.
            await standby.EndSessionsAsync();
            await RunAsync($"""
                DROP TABLE {store}.journal_{Span};
                UPDATE {store}.base_position SET generation = (SELECT generation FROM {store}_standby.base_position)
                """);
            await MeetEndedConnectionAsync(session);

            var move = await Record.ExceptionAsync(() => session.MoveBaseAsync(Span / 2, new byte[] { 1 }, token).AsTask());
            var leads = await ProviderFailures.ConfirmAsync(session, token);

            Assert.Equal((LatticeErrorEnum.LeadershipLost, false), ((move as LatticeException)?.Error, leads));
        });

        await ProviderWrites.InSessionAsync(provider, async (_, _) => Assert.Equal(2, await PartitionsAsync(store)));
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_session_whose_move_lost_its_reply_leads_on_and_saves_the_next_checkpoint_whether_the_move_stands_or_not(bool stands)
    {
        var store = stands ? "unheard_move" : "unsent_move";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderLosses.UnheardMoveAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, store), async move =>
        {
            if (stands)
            {
                proxy.DropRepliesOfLast();
            }
            else
            {
                proxy.StallLast();
            }

            using var attempt = new CancellationTokenSource();
            var moved = move(attempt.Token);
            await Eventually.HoldsAsync(async _ => stands ? await PositionAsync(store) == 2 : proxy.HeldBytes > 0,
                "The move did not come as far as the test needs.");
            await attempt.CancelAsync();
            try
            {
                await moved;
            }
            finally
            {
                proxy.Restore();
            }
        });
    }

    // The base is saved beside the check: the store answered with the count before the save, which was confirmed meanwhile.
    [PostgreSqlFact]
    public async Task A_check_of_the_leadership_that_the_store_answered_before_a_save_beside_it_was_confirmed_does_not_end_the_leadership()
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(proxy.ConnectionString, "beside_check"), async (session, token) =>
        {
            proxy.HoldReplies();
            var check = session.ConfirmLeadershipAsync(token).AsTask();
            await Eventually.HoldsAsync(() => proxy.HeldReplies > 0, "The store did not answer the check.");
            await session.SaveBaseAsync(default, _root, ProgressReports.Ignored, token);

            proxy.ReleaseReplies();

            Assert.True(await check);
        }, create: true);
    }

    // With nothing lost the saves before the cut are in the store, and a large base is saved over a network that cuts its
    // connection now and then.
    [PostgreSqlFact]
    public async Task A_checkpoint_goes_on_after_its_connection_ended_between_two_of_its_calls()
    {
        const string store = "cut_checkpoint";
        await using var standby = new Standby(database.ConnectionString, store);
        await ProviderWrites.InSessionAsync(new LatticePostgreSqlProvider(standby.ConnectionString, store), async (session, token) =>
        {
            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token);
            await session.SaveBaseAsync(default, _root, ProgressReports.Ignored, token);
            await standby.EndSessionsAsync();
            await MeetEndedConnectionAsync(session);

            await session.MoveBaseAsync(1, new byte[] { 1 }, token);

            Assert.True(await ProviderFailures.ConfirmAsync(session, token));
        }, create: true);

        Assert.Equal(1, await PositionAsync(store));
    }

    // A connection can be refused while nothing is lost, for example when the machine of the master has no socket left. The
    // call sent nothing, so the store is as it was, and the same call succeeds once connections pass.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_or_a_move_whose_new_connection_is_refused_is_unavailable_changes_nothing_and_can_be_made_again(bool moving)
    {
        var store = moving ? "refused_move" : "refused_save";
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var provider = new LatticePostgreSqlProvider(proxy.ConnectionString, store);
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            await session.CommitAsync(0, 1, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(1)) }, ProgressReports.Ignored, token);
            await session.SaveBaseAsync(default, _root, ProgressReports.Ignored, token);
            await session.MoveBaseAsync(1, new byte[] { 1 }, token);
            await session.CommitAsync(1, 2, new byte[] { 1 }, new[] { ProviderWrites.Success(ProviderWrites.Admission(2)) }, ProgressReports.Ignored, token);
            if (moving)
            {
                await SaveSecondAsync();
            }

            var before = await BaseAsync(store);
            proxy.Cut();
            await MeetEndedConnectionAsync(session);
            var failure = await Record.ExceptionAsync(CallAsync);
            var after = await BaseAsync(store);
            proxy.Restore();

            // The session has a connection again before its next call.
            var leads = await ProviderFailures.ConfirmAsync(session, token);

            var refused = Assert.IsType<LatticeException>(failure);
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
            Assert.IsType<NpgsqlException>(refused.InnerException);
            Assert.Equal(before, after);
            Assert.True(leads, "The session lost the leadership of a store that lost nothing.");
            await CallAsync();

            Task CallAsync() => moving ? session.MoveBaseAsync(2, new byte[] { 2 }, token).AsTask() : SaveSecondAsync();

            Task SaveSecondAsync() => session.SaveBaseAsync(default,
                new[] { new LatticeSavedRoot(1, new byte[] { 2 }, 2, new ReadOnlySequence<byte>([20])) }, ProgressReports.Ignored, token).AsTask();
        }, create: true);

        // The second write is in the base, and in the journal as long as the position is before it.
        await ProviderWrites.InSessionAsync(provider, async (session, token) =>
        {
            Assert.Equal((2UL, moving ? 2UL : 1UL), (session.HeadAtOpen.Sequence, session.HeadAtOpen.BaseSequence));
            Assert.Equal([[10], [20]], (await ProviderBase.ReadAsync(session, token)).OrderBy(image => image[0]));
            if (!moving)
            {
                await ReadJournalAsync(session, 2, token);
            }
        });
    }

    private static readonly LatticeSavedRoot[] _root = [new(1, new byte[] { 1 }, 1, new ReadOnlySequence<byte>([10]))];

    private static async Task ReadJournalAsync(ILatticePersistenceSession session, ulong sequence, CancellationToken token)
    {
        await foreach (var entry in session.ReadJournalAsync(sequence - 1, sequence, token))
        {
            Assert.Equal(sequence, entry.Sequence);
        }
    }

    // Once the sessions of the store have ended: the first call of the base fails with its connection, and the next one
    // opens another.
    private static Task MeetEndedConnectionAsync(ILatticePersistenceSession session) => Assert.ThrowsAsync<LatticeException>(() =>
        session.SaveBaseAsync(default, default, ProgressReports.Ignored, TestContext.Current.CancellationToken).AsTask());

    private static async Task<EngineDatabase> OpenAsync(string connectionString, string store, TimeSpan interval, Func<Task?>? beforeRemovals = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = new LatticePostgreSqlProvider(connectionString, store),
            Schema = DurableSchema.Compile(),
            LeadershipCheckInterval = interval,
            CheckpointAge = TimeSpan.FromDays(1),
            PersistenceAttemptTimeout = TestWait.Bound,
        }, new EngineTestInputs { BeforeCheckpointRemovals = _ => beforeRemovals?.Invoke() ?? Task.CompletedTask });
        await master.OpenAsync();
        return master;
    }

    private async Task<decimal> PositionAsync(string store) => (decimal)(await RunAsync($"SELECT sequence FROM {store}.base_position"))!;

    // The position with its state and its count of transactions, and every row.
    private async Task<string> BaseAsync(string store) => (string)(await RunAsync(
        $"SELECT concat(p, (SELECT array_agg(b ORDER BY b.root_id) FROM {store}.base b)) FROM {store}.base_position p"))!;

    private async Task<long> PartitionsAsync(string store) =>
        (long)(await RunAsync($"SELECT count(*) FROM pg_inherits WHERE inhparent = '{store}.journal'::regclass"))!;

    private async Task<object?> RunAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
