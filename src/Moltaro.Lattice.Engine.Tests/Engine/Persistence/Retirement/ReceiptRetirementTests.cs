using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Retirement;

// A durable master removes the receipts of the generations it retired, in order, once admission is closed, the
// window from the start of the generation and every promised expiry have passed and no attempt of it is unsettled;
// the retired boundary is durable before the receipts go (docs/design/operation-retry-protocol.md, "Expiry, cleanup
// and crash ordering"). The receipts of the store are those of ControlledProvider; a test runs one retirement with
// EngineDatabase.RetireReceiptsAsync, except where the master's own work is stated.
public sealed class ReceiptRetirementTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan Generation = WriteCoordinator.GenerationDuration;

    // Long past the retention, the window and the promises of the generations of the writes before it.
    private static readonly TimeSpan Expired = Retention + (3 * Generation);

    // The master's own work, on one clock for the operations, the leadership, the delivery and the checkpoints, which
    // the test moves a check of the leadership at a time.
    [Fact]
    public async Task Under_sustained_writes_with_a_short_retention_the_receipts_stay_bounded_across_restarts()
    {
        const int Writes = 20;
        const int Generations = 5;
        const int Restarts = 4;
        var interval = TimeSpan.FromSeconds(5);
        var retention = TimeSpan.FromSeconds(30);

        // A receipt lives through its generation, the promise of its retention and the generation that retires it.
        const int MostReceipts = 3 * Writes;
        var provider = new ControlledProvider();
        var time = new ControlledTime();

        for (var run = 0; run < Restarts; run++)
        {
            var master = EngineDatabase.Create(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Schema = PieceSchema.Schema,
                PersistenceProvider = provider,
                OperationRetention = retention,
                PersistenceAttemptTimeout = TimeSpan.FromHours(1),
                LeadershipCheckInterval = interval,
            }, new EngineTestInputs
            {
                OperationTime = time,
                LeadershipTime = time,
                DeliveryTime = time,
                PositionWaitTime = time,
                CheckpointTime = time,
            });

            await using (master)
            {
                await master.OpenAsync().AsTask().WaitAsync(Bound);
                await WatchingAsync(time, waits: 3);
                var pieces = master.Set<PieceSchema.Piece>();
                for (var generation = 0; generation < Generations; generation++)
                {
                    for (var write = 0; write < Writes; write++)
                    {
                        await pieces.UpsertAsync(PieceSchema.Of(write, 4)).AsTask().WaitAsync(Bound);
                    }

                    for (var moved = TimeSpan.Zero; moved < Generation; moved += interval)
                    {
                        var arms = time.ArmCount;
                        time.Advance(interval);
                        time.DeliverDueTimers();
                        await Eventually.HoldsAsync(() => time.ArmCount > arms, "The master did not wait for its next check.");
                    }

                    await Eventually.HoldsAsync(() =>
                    {
                        time.DeliverDueTimers();
                        return provider.Receipts.Count <= MostReceipts;
                    }, $"The store holds {provider.Receipts.Count} receipts after {Writes} writes in each of {generation + 1} generations of run {run + 1}.");
                }
            }
        }

        Assert.InRange(provider.Receipts.Count, 0, MostReceipts);
    }

    [Fact]
    public async Task A_retirement_removes_only_expired_receipts_and_an_unexpired_outcome_still_resolves()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, retention: Retention);
        var pieces = master.Set<PieceSchema.Piece>();
        var old = await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        time.Advance(Expired);
        var recent = await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(Bound);

        Assert.Equal(1, await master.RetireReceiptsAsync().WaitAsync(Bound));

        Assert.False(provider.Receipts.ContainsKey(old.OperationId));
        Assert.True(provider.Receipts.ContainsKey(recent.OperationId));
        Assert.Equal(LatticeOperationStateEnum.Expired, (await master.GetOperationStatusAsync(old.OperationId).AsTask().WaitAsync(Bound)).State);
        var status = await master.GetOperationStatusAsync(recent.OperationId).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
        Assert.Equal(recent.Position, status.Result?.Position);
        var journaled = provider.Journal.Count;
        var repeat = await pieces.InsertAsync(PieceSchema.Of(2, 4), recent.OperationId).AsTask().WaitAsync(Bound);
        Assert.Equal(recent.Position, repeat.Position);
        Assert.Equal(journaled, provider.Journal.Count);
    }

    // The store commits the write and its reply is lost, and the store cannot be reached until the test says so:
    // the outcome is unknown while the write's generation expires. A retirement started meanwhile removes nothing
    // until the outcome is settled, so the caller receives the write's own result.
    [Fact]
    public async Task An_attempt_whose_outcome_is_unknown_keeps_its_receipt_until_it_is_settled()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, time, retention: Retention, leadership: leadership,
            recovery: TimeSpan.FromHours(1));
        var reachable = false;
        var id = default(LatticeOperationId);
        var removedWhileUnsettled = false;
        provider.Committed = () =>
        {
            provider.Committed = null;
            throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The reply of the commit was lost.");
        };
        provider.Confirming = _ => Volatile.Read(ref reachable)
            ? Task.FromResult(true)
            : throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.");
        // The outcome is settled once the master has looked up the receipt of the write's ID in the store.
        provider.Removing = (_, _) =>
        {
            removedWhileUnsettled |= !provider.Lookups.Contains(id);
            return Task.CompletedTask;
        };

        var arms = leadership.ArmCount;
        var writing = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        await Eventually.HoldsAsync(() => provider.Confirmations > 0 && leadership.ArmCount > arms,
            "The master did not begin to settle the unknown outcome.");
        id = Assert.Single(Assert.Single(provider.Commits));
        Assert.True(provider.Receipts.ContainsKey(id));

        time.Advance(Expired);
        var retiring = master.RetireReceiptsAsync();
        Volatile.Write(ref reachable, true);
        await DriveAsync(leadership, leadership.ArmCount - 1, writing, TimeSpan.FromSeconds(1));

        var written = await writing.WaitAsync(Bound);
        Assert.Equal(id, written.OperationId);
        Assert.Equal(1UL, written.Position.Sequence);
        var early = await Record.ExceptionAsync(() => retiring.WaitAsync(Bound));
        Assert.True(early is null or LatticeException { Error: LatticeErrorEnum.Unavailable }, $"The retirement started while the outcome was unknown failed: {early}");
        Assert.False(removedWhileUnsettled, "A receipt was removed while the outcome of its attempt was unknown.");
    }

    // An ID that committed, and one of the same generation that never did, are repeated once the generation is
    // retired: neither executes, before and after a restart.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_expired_ID_whose_generation_is_retired_is_never_executed_again_also_after_a_restart(bool committed)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        LatticeOperationId id;
        await using (var master = await OpenAsync(provider, time, retention: Retention))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            var first = await pieces.InsertAsync(PieceSchema.Of(5, 4)).AsTask().WaitAsync(Bound);
            await pieces.DeleteAsync(5L).AsTask().WaitAsync(Bound);
            id = committed ? first.OperationId : new LatticeOperationId(first.OperationId.History, first.OperationId.Generation, Guid.NewGuid());
            time.Advance(Expired);
            await pieces.InsertAsync(PieceSchema.Of(6, 4)).AsTask().WaitAsync(Bound);
            await master.RetireReceiptsAsync().WaitAsync(Bound);
            Assert.False(provider.Receipts.ContainsKey(first.OperationId));

            await ExpectNotExecutedAsync(master, provider, id);
        }

        await using var reopened = await OpenAsync(provider, time, retention: Retention);
        await ExpectNotExecutedAsync(reopened, provider, id);
    }

    // The write was promised ten minutes; the master reopens with a retention of one minute. Five minutes on, a
    // retirement keeps its receipt and a repeat returns its result; once its own promise has passed, the receipt goes.
    [Fact]
    public async Task A_retention_shortened_after_a_write_never_shortens_the_promise_that_write_was_given()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var promised = TimeSpan.FromMinutes(10);
        LatticeWriteResult written;
        await using (var first = await OpenAsync(provider, time, retention: promised))
        {
            written = await first.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        }

        await using var master = await OpenAsync(provider, time, retention: Retention);
        var pieces = master.Set<PieceSchema.Piece>();
        time.Advance(TimeSpan.FromMinutes(5));
        await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(Bound);
        await master.RetireReceiptsAsync().WaitAsync(Bound);
        Assert.True(provider.Receipts.ContainsKey(written.OperationId));
        var journaled = provider.Journal.Count;
        var repeat = await pieces.InsertAsync(PieceSchema.Of(1, 4), written.OperationId).AsTask().WaitAsync(Bound);
        Assert.Equal(written.Position, repeat.Position);
        Assert.Equal(journaled, provider.Journal.Count);

        time.Advance(promised + Generation);
        await pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask().WaitAsync(Bound);
        await master.RetireReceiptsAsync().WaitAsync(Bound);
        Assert.False(provider.Receipts.ContainsKey(written.OperationId));
        Assert.Equal(LatticeOperationStateEnum.Expired, (await master.GetOperationStatusAsync(written.OperationId).AsTask().WaitAsync(Bound)).State);
    }

    // The UTC clock goes back an hour a minute after a write retained for two: five minutes of elapsed time later the
    // write has not expired, and its receipt stays. Once UTC has passed its promise the receipt goes, and a second
    // correction back, before the write, revives nothing, before and after a restart.
    [Fact]
    public async Task A_backward_correction_of_the_clock_delays_expiry_and_never_revives_an_ID()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var retention = TimeSpan.FromMinutes(2);
        LatticeOperationId id;
        await using (var master = await OpenAsync(provider, time, retention: retention))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            var written = await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
            id = written.OperationId;
            time.Advance(TimeSpan.FromMinutes(1));
            await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(Bound);
            time.AdjustUtc(-TimeSpan.FromHours(1));
            time.Advance(TimeSpan.FromMinutes(5));
            await pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask().WaitAsync(Bound);
            await master.RetireReceiptsAsync().WaitAsync(Bound);
            Assert.True(provider.Receipts.ContainsKey(id));
            Assert.Equal(LatticeOperationStateEnum.Committed, (await master.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
            await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound);

            time.Advance(TimeSpan.FromHours(1));
            await pieces.InsertAsync(PieceSchema.Of(4, 4)).AsTask().WaitAsync(Bound);
            await master.RetireReceiptsAsync().WaitAsync(Bound);
            Assert.False(provider.Receipts.ContainsKey(id));

            time.AdjustUtc(-TimeSpan.FromHours(2));
            await pieces.InsertAsync(PieceSchema.Of(5, 4)).AsTask().WaitAsync(Bound);
            await ExpectNotExecutedAsync(master, provider, id, PieceSchema.Of(1, 4));
        }

        await using var reopened = await OpenAsync(provider, time, retention: retention);
        await ExpectNotExecutedAsync(reopened, provider, id, PieceSchema.Of(1, 4));
    }

    // The process stops where the receipts of the retired generations would be removed: the store is lost to the
    // master there, as to a process that ended. The receipts stay, their IDs are expired after a reopen and execute
    // nothing, and the next retirement removes them.
    [Fact]
    public async Task A_crash_between_marking_generations_retired_and_removing_their_receipts_leaves_extra_receipts_that_a_later_retirement_removes()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        LatticeWriteResult[] old;
        await using (var master = await OpenAsync(provider, time, retention: Retention))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            old = [await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound), await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(Bound)];
            await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound);
            await pieces.DeleteAsync(2L).AsTask().WaitAsync(Bound);
            time.Advance(Expired);
            await pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask().WaitAsync(Bound);

            // The retirement marks the generations retired by a commit of its own, which changes the admission state.
            var commits = provider.StateCommits + provider.Commits.Count;
            var state = provider.Head.AdmissionState.ToArray();
            var reached = false;
            var markedFirst = false;
            provider.Removing = (_, _) =>
            {
                reached = true;
                markedFirst = provider.StateCommits + provider.Commits.Count > commits
                    && !provider.Head.AdmissionState.Span.SequenceEqual(state);
                throw new LatticeException(LatticeErrorEnum.LeadershipLost, "The process stopped here.");
            };
            provider.Confirming = _ => Task.FromResult(false);

            Assert.NotNull(await Record.ExceptionAsync(() => master.RetireReceiptsAsync()).AsTask().WaitAsync(Bound));
            Assert.True(reached, "The retirement did not reach the removal of the receipts.");
            Assert.True(markedFirst, "The retirement removed receipts before a commit marked their generations retired.");
            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted, "The master did not stop with its store.");
        }

        provider.Removing = null;
        provider.Confirming = null;
        Assert.All(old, written => Assert.True(provider.Receipts.ContainsKey(written.OperationId)));

        await using var reopened = await OpenAsync(provider, time, retention: Retention);
        foreach (var (written, key) in old.Zip(new long[] { 1, 2 }))
        {
            await ExpectNotExecutedAsync(reopened, provider, written.OperationId, PieceSchema.Of(key, 4));
        }

        Assert.True(await reopened.RetireReceiptsAsync().WaitAsync(Bound) >= old.Length);
        Assert.All(old, written => Assert.False(provider.Receipts.ContainsKey(written.OperationId)));
    }

    // A repeat of the expired ID with the insert given, piece 5 unless another is given, which is not stored: it
    // fails as expired, nothing reaches the journal, and the piece stays absent.
    private static async Task ExpectNotExecutedAsync(EngineDatabase master, ControlledProvider provider, LatticeOperationId id,
        PieceSchema.Piece? insert = null)
    {
        var piece = insert ?? PieceSchema.Of(5, 4);
        var pieces = master.Set<PieceSchema.Piece>();
        Assert.Null(pieces.Get(piece.Id));
        var journaled = provider.Journal.Count;

        await FailureAsync(pieces.InsertAsync(piece, id).AsTask(), LatticeErrorEnum.OperationExpired, id);

        Assert.Equal(journaled, provider.Journal.Count);
        Assert.Null(pieces.Get(piece.Id));
        Assert.Equal(LatticeOperationStateEnum.Expired, (await master.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
    }
}
