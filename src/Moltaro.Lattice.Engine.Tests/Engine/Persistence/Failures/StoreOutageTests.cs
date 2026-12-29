using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// While a Durable master cannot reach its store, writes wait within one deadline of the storage recovery wait
// (LatticeDatabaseOptions.PersistenceRecoveryTimeout); reads go on. A commit whose outcome is unknown is
// settled by its operation ID once the leadership is back: published when it reached the store, sent again
// when it did not. When the deadline passes, a write that may have committed is reported uncertain, every
// other is refused, and none of them runs later.
public sealed class StoreOutageTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unknown_commit_is_settled_by_its_operation_id_once_the_store_is_back_and_runs_exactly_once(bool reached)
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add, leadership: leadership, interval: TimeSpan.FromDays(1));
        var unreachable = 2;
        provider.Confirming = _ => unreachable-- > 0
            ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.")
            : Task.FromResult(true);
        if (reached)
        {
            provider.Committed = () =>
            {
                provider.Committed = null;
                throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "Lost reply.");
            };
        }
        else
        {
            provider.Committing = _ =>
            {
                provider.Committing = null;
                return Task.FromException(new IOException("The connection ended before the commit arrived."));
            };
        }

        var arms = leadership.ArmCount;
        var write = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        await DriveAsync(leadership, arms, write, Step);
        var result = await write;
        Assert.Equal(ids[0], result.OperationId);
        Assert.Equal(1UL, result.Position.Sequence);
        Assert.Equal(3, provider.Confirmations);
        Assert.Equal(reached ? 1 : 2, provider.Commits.Count);
        Assert.Single(provider.Journal);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(2UL, (await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4))).Position.Sequence);
    }

    // The store answers again, but not the question whether the group is in it.
    [Theory]
    [InlineData(LatticeErrorEnum.Unavailable, false)]
    [InlineData(LatticeErrorEnum.Unavailable, true)]
    [InlineData(LatticeErrorEnum.LeadershipLost, false)]
    [InlineData(LatticeErrorEnum.LeadershipLost, true)]
    public async Task A_group_in_doubt_is_neither_sent_again_nor_told_as_refused_while_the_lookup_of_its_receipt_fails(
        LatticeErrorEnum error, bool lasts)
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        var ids = new List<LatticeOperationId>();
        await using (var master = await OpenAsync(provider, capture: ids.Add, leadership: leadership, interval: TimeSpan.FromDays(1)))
        {
            provider.Committed = () =>
            {
                provider.Committed = null;
                throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "Lost reply.");
            };
            var failures = lasts ? int.MaxValue : 2;
            provider.LookingUp = _ => failures-- > 0
                ? Task.FromException(new LatticeException(error, "The lookup failed."))
                : Task.CompletedTask;

            var arms = leadership.ArmCount;
            var write = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
            await DriveAsync(leadership, arms, write, Step);
            if (lasts)
            {
                await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, ids[0]);
            }
            else
            {
                Assert.Equal(1UL, (await write).Position.Sequence);
            }

            Assert.True(provider.Lookups.Count > 2);
            Assert.Single(provider.Commits);
            Assert.Equal(lasts ? LatticeDatabaseStateEnum.Faulted : LatticeDatabaseStateEnum.Ready, master.State);
        }

        provider.LookingUp = null;
        await using var reopened = await OpenAsync(provider);
        Assert.Equal(LatticeOperationStateEnum.Committed, (await reopened.GetOperationStatusAsync(ids[0])).State);
        Assert.Single(provider.Journal);
    }

    [Fact]
    public async Task A_retry_whose_receipt_lookup_lost_the_store_waits_for_it_and_returns_the_result_of_the_original_write()
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, leadership: leadership, interval: TimeSpan.FromDays(1));
        var pieces = master.Set<PieceSchema.Piece>();
        var original = await pieces.InsertAsync(PieceSchema.Of(1, 4));
        provider.LookingUp = _ =>
        {
            provider.LookingUp = null;
            return Task.FromException(new LatticeException(LatticeErrorEnum.LeadershipLost, "Session ended."));
        };
        var unreachable = 2;
        provider.Confirming = _ => unreachable-- > 0
            ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.")
            : Task.FromResult(true);

        var arms = leadership.ArmCount;
        var retry = pieces.InsertAsync(PieceSchema.Of(1, 4), original.OperationId).AsTask();
        await DriveAsync(leadership, arms, retry, Step);
        Assert.Equal(original, await retry);
        Assert.Equal(3, provider.Confirmations);
        Assert.Equal(2, provider.Lookups.Count);
        Assert.Single(provider.Journal);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [Fact]
    public async Task Writes_wait_within_one_recovery_deadline_and_are_then_reported_uncertain_or_refused_and_never_run_later()
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        var recovery = TimeSpan.FromSeconds(10);
        var ids = new List<LatticeOperationId>();
        await using (var master = await OpenAsync(provider, capture: ids.Add, leadership: leadership,
            recovery: recovery, interval: TimeSpan.FromDays(1)))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(9, 9));
            provider.Confirming = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.");
            provider.Committed = () =>
            {
                provider.Committed = null;
                throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "Lost reply.");
            };

            var arms = leadership.ArmCount;
            var uncertain = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
            await Eventually.HoldsAsync(() => provider.Confirmations > 0, "The master did not try to reach its store.");
            var queued = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
            using var caller = new CancellationTokenSource();
            var cancelled = pieces.InsertAsync(PieceSchema.Of(3, 4), caller.Token).AsTask();

            // A caller may give up while its write waits; reads go on from what is published.
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Bound));
            Assert.Equal(9, pieces.Get(9L)!.Name.Length);
            Assert.Null(pieces.Get(1L));
            Assert.False(queued.IsCompleted);

            // Every failed attempt leaves the deadline where the first failure put it.
            var waited = await DriveAsync(leadership, arms, uncertain, Step);
            Assert.InRange(waited, recovery, recovery + Step);
            Assert.True(provider.Confirmations > 2);
            await FailureAsync(uncertain, LatticeErrorEnum.IndeterminateOutcome, ids[1]);
            await FailureAsync(queued, LatticeErrorEnum.Unavailable, ids[2]);
            Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => pieces.Get(9L)).Error);
        }

        // The store came back: the uncertain write committed once, the others never ran.
        provider.Confirming = null;
        await using var reopened = await OpenAsync(provider);
        var stored = reopened.Set<PieceSchema.Piece>();
        Assert.Equal(LatticeOperationStateEnum.Committed, (await reopened.GetOperationStatusAsync(ids[1])).State);
        Assert.NotNull(stored.Get(1L));
        Assert.Null(stored.Get(2L));
        Assert.Null(stored.Get(3L));
        Assert.False(provider.Receipts.ContainsKey(ids[2]));
        Assert.False(provider.Receipts.ContainsKey(ids[3]));
        Assert.Equal(2, provider.Journal.Count);
    }

    // As while a synchronous standby is away. The master commits by itself once a generation is due, a minute at the most
    // (WriteCoordinator.RotateGenerationsAsync).
    [Fact]
    public async Task An_idle_master_whose_store_stops_confirming_notices_it_without_a_write()
    {
        var provider = new ControlledProvider();
        var operation = new ControlledTime();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, operation, leadership: leadership, recovery: TimeSpan.FromSeconds(10),
            interval: TimeSpan.FromDays(1));
        provider.Committing = _ => Task.FromException(Unconfirmed());
        provider.Confirming = _ => Task.FromException<bool>(Unconfirmed());

        var arms = leadership.ArmCount;
        operation.Advance(WriteCoordinator.GenerationDuration);
        await Eventually.HoldsAsync(() =>
        {
            operation.DeliverDueTimers();
            return provider.Confirmations > 0;
        }, "The idle master did not find that its store confirms nothing.");
        var faulted = Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The idle master stayed Ready.");
        await DriveAsync(leadership, arms, faulted, Step);
        await faulted;

        Assert.Empty(provider.Commits);

        static LatticeException Unconfirmed() => new(LatticeErrorEnum.IndeterminateOutcome, "The store did not confirm the commit.");
    }
}
