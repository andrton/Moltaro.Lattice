using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Retirement.Breaker;

// A retirement stopped at each of its steps, the store lost or kept: before the mark commits, after it commits with
// its reply lost, between two removals and after a removal whose reply is lost. A crash only leaves receipts behind,
// a repeat of an ID of a retired generation fails as expired and executes nothing, and every removal finds what
// RemovalGuard checks (docs/design/operation-retry-protocol.md, "Expiry, cleanup and crash ordering").
public sealed class RetirementCrashProbes
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan Expired = Retention + (3 * WriteCoordinator.GenerationDuration);

    // More than one removal takes: a retirement removes them in two calls.
    private const int ManyWrites = 1_050;

    private const int ReceiptsPerRemoval = 1_000;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    // The master starts a check of its leadership during the first removal, as it may at any time. The store is lost
    // only where the process stops, at the second removal, so the check changes nothing whichever removal it follows.
    [Fact]
    public async Task A_crash_between_two_removals_leaves_only_expired_receipts_whose_IDs_execute_nothing_and_the_next_retirement_removes_them()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        var guard = new RemovalGuard(provider);
        var (old, recent) = await WriteAndExpireAsync(provider, time, ManyWrites, async (master, _) =>
        {
            guard.Then = (call, _) => call switch
            {
                1 => CheckLeadershipAfterAsync(leadership),
                2 => throw StoppedAndLost(provider),
                _ => Task.CompletedTask,
            };

            Assert.NotNull(await Record.ExceptionAsync(() => master.RetireReceiptsAsync()).AsTask().WaitAsync(TestWait.Bound));
            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The master did not stop with its store.");
        }, leadership);

        guard.Then = null;
        provider.Confirming = null;
        Assert.Equal(2, guard.Calls);
        Assert.Equal(ManyWrites + 1 - ReceiptsPerRemoval, ReceiptsOf(provider, old[0].Generation));
        Assert.True(provider.Receipts.ContainsKey(recent.OperationId));

        await using var reopened = await OpenAsync(provider, time, retention: Retention);
        await ExpectExpiredAsync(reopened, provider, old, old.FindIndex(id => !provider.Receipts.ContainsKey(id)));
        await ExpectExpiredAsync(reopened, provider, old, old.FindIndex(provider.Receipts.ContainsKey));
        await ExpectRetiredAsync(reopened, provider, old, recent);
        Assert.Empty(guard.Violations);
    }

    // The store is lost only where the process stops, so that a check of the leadership before the mark finds it led.
    [Fact]
    public async Task A_crash_before_the_mark_commits_removes_no_receipt_and_the_reopened_master_retires_them()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var guard = new RemovalGuard(provider);
        byte[] state = [];
        var (old, recent) = await WriteAndExpireAsync(provider, time, 3, async (master, _) =>
        {
            var commits = provider.StateCommits;
            state = provider.Head.AdmissionState.ToArray();
            provider.Committing = _ => provider.StateCommits > commits ? throw StoppedAndLost(provider) : Task.CompletedTask;

            Assert.NotNull(await Record.ExceptionAsync(() => master.RetireReceiptsAsync()).AsTask().WaitAsync(TestWait.Bound));
            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The master did not stop with its store.");
        });

        provider.Committing = null;
        provider.Confirming = null;
        Assert.Equal(0, guard.Calls);
        Assert.True(provider.Head.AdmissionState.Span.SequenceEqual(state), "The mark reached the store although its commit failed.");
        Assert.All(old, id => Assert.True(provider.Receipts.ContainsKey(id)));

        await using var reopened = await OpenAsync(provider, time, retention: Retention);
        await ExpectExpiredAsync(reopened, provider, old, 0);
        await ExpectRetiredAsync(reopened, provider, old, recent);
        Assert.Empty(guard.Violations);
    }

    // The mark commits and its reply is lost. With the store lost the master stops before it removes anything; with
    // the store kept it settles the mark by sending it again and removes the receipts. The store is lost with the
    // reply, so that a check of the leadership before the mark finds it led.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_mark_whose_reply_is_lost_is_durable_before_any_receipt_goes_with_the_store_lost_or_kept(bool lost)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var guard = new RemovalGuard(provider);
        var (old, recent) = await WriteAndExpireAsync(provider, time, 3, async (master, written) =>
        {
            var old = written.Old;
            var commits = provider.StateCommits;
            provider.Committed = () =>
            {
                if (provider.StateCommits > commits)
                {
                    provider.Committed = null;
                    if (lost)
                    {
                        Lose(provider);
                    }

                    throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The reply of the commit was lost.");
                }
            };
            if (lost)
            {
                Assert.NotNull(await Record.ExceptionAsync(() => master.RetireReceiptsAsync()).AsTask().WaitAsync(TestWait.Bound));
                await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The master did not stop with its store.");
                Assert.Equal(0, guard.Calls);
                Assert.All(old, id => Assert.True(provider.Receipts.ContainsKey(id)));
                Assert.True(AdmissionState.Open(provider.Head, 0, Retention.Ticks).Retired >= old[0].Generation);
            }
            else
            {
                Assert.Equal(old.Count + 1, await master.RetireReceiptsAsync().WaitAsync(TestWait.Bound));
                Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
                Assert.Equal(0, ReceiptsOf(provider, old[0].Generation));
                await ExpectExpiredAsync(master, provider, old, 1);
            }
        });

        provider.Confirming = null;
        await using var reopened = await OpenAsync(provider, time, retention: Retention);
        await ExpectExpiredAsync(reopened, provider, old, 2);
        await ExpectRetiredAsync(reopened, provider, old, recent);
        Assert.Empty(guard.Violations);
    }

    // The store removes the receipts and the reply is lost; the store stays. The master removes again, which removes
    // none, keeps the receipt that has not expired and stays Ready.
    [Fact]
    public async Task A_removal_whose_reply_is_lost_after_it_removed_is_repeated_and_removes_nothing_unexpired()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var guard = new RemovalGuard(provider);
        var (old, recent) = await WriteAndExpireAsync(provider, time, 3, async (master, written) =>
        {
            var (old, recent) = written;
            guard.Then = (call, through) =>
            {
                if (call == 1)
                {
                    foreach (var id in provider.Receipts.Keys.Where(id => id.Generation <= through).ToList())
                    {
                        provider.Receipts.Remove(id);
                    }

                    throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The reply of the removal was lost.");
                }

                return Task.CompletedTask;
            };

            await master.RetireReceiptsAsync().WaitAsync(TestWait.Bound);

            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.True(guard.Calls >= 2, "The master did not remove again after the reply was lost.");
            Assert.Equal(0, ReceiptsOf(provider, old[0].Generation));
            Assert.True(provider.Receipts.ContainsKey(recent.OperationId));
            await ExpectExpiredAsync(master, provider, old, 0);
        });

        guard.Then = null;
        await using var reopened = await OpenAsync(provider, time, retention: Retention);
        await ExpectExpiredAsync(reopened, provider, old, 1);
        await ExpectRetiredAsync(reopened, provider, old, recent);
        Assert.Empty(guard.Violations);
    }

    // A write retained for a minute, then the master reopens with ten: the next write is promised ten minutes. Five
    // minutes on, a retirement removes the first receipt and keeps the second, whose repeat returns its result.
    [Fact]
    public async Task A_retention_lengthened_at_a_reopen_keeps_the_receipt_of_a_write_promised_the_longer_one()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var guard = new RemovalGuard(provider);
        var longer = TimeSpan.FromMinutes(10);
        LatticeWriteResult first;
        await using (var master = await OpenAsync(provider, time, retention: Retention))
        {
            first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(TestWait.Bound);
        }

        time.Advance(TimeSpan.FromSeconds(10));
        await using var reopened = await OpenAsync(provider, time, retention: longer);
        var pieces = reopened.Set<PieceSchema.Piece>();
        var second = await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(TestWait.Bound);
        time.Advance(TimeSpan.FromMinutes(5));
        await pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask().WaitAsync(TestWait.Bound);

        await reopened.RetireReceiptsAsync().WaitAsync(TestWait.Bound);

        Assert.False(provider.Receipts.ContainsKey(first.OperationId));
        Assert.True(provider.Receipts.ContainsKey(second.OperationId), "The receipt of a write promised ten minutes was removed after five.");
        var journaled = provider.Journal.Count;
        var repeat = await pieces.InsertAsync(PieceSchema.Of(2, 4), second.OperationId).AsTask().WaitAsync(TestWait.Bound);
        Assert.Equal(second.Position, repeat.Position);
        Assert.Equal(journaled, provider.Journal.Count);
        Assert.Empty(guard.Violations);
    }

    // Upserts piece 1 the count of times given, each with a name of its own length, then deletes it: the IDs of the
    // upserts and of the delete share the first generation. The clock then passes their expiry and one more insert
    // rotates; the step given runs on that master with what was written, and the master is closed after it. The
    // master checks its leadership on the clock given, or every Interval of the system clock.
    private static async Task<(List<LatticeOperationId> Old, LatticeWriteResult Recent)> WriteAndExpireAsync(
        ControlledProvider provider, ControlledTime time, int writes,
        Func<EngineDatabase, (List<LatticeOperationId> Old, LatticeWriteResult Recent), Task> step,
        ControlledTime? leadership = null)
    {
        var old = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, time, retention: Retention, leadership: leadership, interval: Interval);
        var pieces = master.Set<PieceSchema.Piece>();
        for (var write = 0; write < writes; write++)
        {
            old.Add((await pieces.UpsertAsync(PieceSchema.Of(1, NameOf(write))).AsTask().WaitAsync(TestWait.Bound)).OperationId);
        }

        await pieces.DeleteAsync(1L).AsTask().WaitAsync(TestWait.Bound);
        Assert.All(old, id => Assert.Equal(old[0].Generation, id.Generation));
        time.Advance(Expired);
        var recent = await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(TestWait.Bound);
        Assert.True(recent.OperationId.Generation > old[0].Generation + 1);

        await step(master, (old, recent));
        return (old, recent);
    }

    private static int NameOf(int write) => (write % 7) + 1;

    private static int ReceiptsOf(ControlledProvider provider, long generation) =>
        provider.Receipts.Keys.Count(id => id.Generation == generation);

    private static LatticeException Stopped() => new(LatticeErrorEnum.LeadershipLost, "The process stopped here.");

    // The process stops here and its store is lost for good from now on.
    private static LatticeException StoppedAndLost(ControlledProvider provider)
    {
        Lose(provider);
        return Stopped();
    }

    // From now on every confirmation of the leadership finds the store lost.
    private static void Lose(ControlledProvider provider) => provider.Confirming = _ => Task.FromResult(false);

    // Starts the master's check of its leadership while a removal holds the turn of the store, and returns once the
    // check has armed the deadline of its wait for that turn (DurableStore.CheckLeadershipAsync); whether it takes the
    // turn before the next removal or after it is left open.
    private static async Task CheckLeadershipAfterAsync(ControlledTime leadership)
    {
        await Eventually.HoldsAsync(() => leadership.ArmedTimers > 0, "The master does not wait for its next check of the leadership.");
        var arms = leadership.ArmCount;
        leadership.Advance(Interval);
        leadership.DeliverDueTimers();
        await Eventually.HoldsAsync(() => leadership.ArmCount > arms, "The master did not start a check of its leadership.");
    }

    // A repeat of the upsert of the index given, with its own arguments: it fails as expired, nothing reaches the
    // journal, and piece 1, deleted after it, stays absent.
    private static async Task ExpectExpiredAsync(EngineDatabase master, ControlledProvider provider, List<LatticeOperationId> old, int write)
    {
        var pieces = master.Set<PieceSchema.Piece>();
        var journaled = provider.Journal.Count;
        var id = old[write];

        await FailureAsync(pieces.UpsertAsync(PieceSchema.Of(1, NameOf(write)), id).AsTask(),
            LatticeErrorEnum.OperationExpired, id);

        Assert.Equal(journaled, provider.Journal.Count);
        Assert.Null(pieces.Get(1L));
    }

    // A retirement removes every receipt of the old generation that is left and keeps the recent one, whose repeat
    // returns its result.
    private static async Task ExpectRetiredAsync(EngineDatabase master, ControlledProvider provider, List<LatticeOperationId> old,
        LatticeWriteResult recent)
    {
        var left = ReceiptsOf(provider, old[0].Generation);

        Assert.Equal(left, await master.RetireReceiptsAsync().WaitAsync(TestWait.Bound));

        Assert.Equal(0, ReceiptsOf(provider, old[0].Generation));
        Assert.True(provider.Receipts.ContainsKey(recent.OperationId));
        var journaled = provider.Journal.Count;
        var repeat = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4), recent.OperationId).AsTask().WaitAsync(TestWait.Bound);
        Assert.Equal(recent.Position, repeat.Position);
        Assert.Equal(journaled, provider.Journal.Count);
    }
}
