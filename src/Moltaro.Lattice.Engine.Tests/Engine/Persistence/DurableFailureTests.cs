using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableFailureTests
{
    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_failed_transition_faults_the_master_and_reopen_distinguishes_rollback_from_lost_confirmation(
        bool admission, bool lostReply)
    {
        var provider = new ControlledProvider();
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, capture: value => id = value);
        using var caller = new CancellationTokenSource();
        var code = lostReply ? LatticeErrorEnum.IndeterminateOutcome : LatticeErrorEnum.Unavailable;
        void Fail()
        {
            caller.Cancel();
            throw new LatticeException(code, "Persistence transition failed.");
        }

        if (admission)
        {
            if (lostReply)
            {
                provider.Admitted = Fail;
            }
            else
            {
                provider.Admitting = _ => Task.Run(Fail);
            }
        }
        else if (lostReply)
        {
            provider.Committed = Fail;
        }
        else
        {
            provider.Committing = _ => Task.Run(Fail);
        }

        var clock = master.Parts!.Clock;
        var piece = PieceSchema.Of(1, 4);
        var write = master.Set<PieceSchema.Piece>().InsertAsync(piece, caller.Token).AsTask();
        await FailureAsync(write, code, id);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        Assert.Equal(0UL, clock.Sequence);
        Assert.Equal(admission ? 0 : 1, provider.Commits.Count);
        Assert.Equal(!admission && lostReply ? 1 : 0, provider.Journal.Count);
        await master.CloseAsync();

        provider.Admitting = null;
        provider.Committing = null;
        provider.Admitted = null;
        provider.Committed = null;
        await using var reopened = await OpenAsync(provider);
        var status = await reopened.GetOperationStatusAsync(id);
        if (admission && !lostReply)
        {
            Assert.Equal(LatticeOperationStateEnum.Unknown, status.State);
        }
        else if (!admission && lostReply)
        {
            Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
        }
        else
        {
            Assert.Equal(LatticeOperationStateEnum.Pending, status.State);
        }

        var pieces = reopened.Set<PieceSchema.Piece>();
        Assert.Equal(!admission && lostReply, pieces.Get(1L) is not null);
        var result = await pieces.InsertAsync(piece, LatticeSession.ForRetry(id));
        Assert.Equal(id, result.OperationId);
        Assert.Equal(1UL, result.Position.Sequence);
        Assert.Single(provider.Journal);
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_definitely_uncommitted_attempt_timeout_is_unavailable_and_faults_the_master(bool admission)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var id = default(LatticeOperationId);
        var timeout = TimeSpan.FromSeconds(3);
        await using var master = await OpenAsync(provider, time, value => id = value, attempt: timeout);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task StallAsync(CancellationToken token)
        {
            entered.SetResult(token);
            return Task.Delay(Bound, token);
        }

        if (admission)
        {
            provider.Admitting = StallAsync;
        }
        else
        {
            provider.Committing = StallAsync;
        }

        var write = master.Set("Piece").DeleteAsync(1L).AsTask();
        var deadline = await entered.Task.WaitAsync(Bound);
        time.Advance(timeout - TimeSpan.FromTicks(1));
        time.DeliverDueTimers();
        Assert.False(deadline.IsCancellationRequested);
        time.Advance(TimeSpan.FromTicks(1));
        time.DeliverDueTimers();
        Assert.True(deadline.IsCancellationRequested);
        await FailureAsync(write, LatticeErrorEnum.Unavailable, id);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        Assert.Empty(provider.Journal);
        Assert.Equal(!admission, provider.Receipts.ContainsKey(id));
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task An_unavailable_lookup_cannot_authorize_a_repeat_or_masquerade_as_a_confirmed_result()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var original = await master.Set("Piece").DeleteAsync(1L);
        await master.CloseAsync();

        await using var next = await OpenAsync(provider);
        provider.LookingUp = _ => Task.FromException(new LatticeException(LatticeErrorEnum.Unavailable, "No receipt response."));
        var id = original.OperationId;
        var unknown = await next.GetOperationStatusAsync(id);
        Assert.Equal(LatticeOperationStateEnum.Unknown, unknown.State);
        Assert.Null(unknown.Result);
        await FailureAsync(next.Set("Piece").DeleteAsync(1L, LatticeSession.ForRetry(id)).AsTask(),
            LatticeErrorEnum.Unavailable, id);
        var unused = new LatticeOperationId(id.History, id.Generation, Guid.NewGuid());
        await FailureAsync(next.Set("Piece").DeleteAsync(1L, LatticeSession.ForRetry(unused)).AsTask(),
            LatticeErrorEnum.Unavailable, unused);
        Assert.Single(provider.Receipts);
        Assert.Single(provider.Commits);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, next.State);
        provider.LookingUp = null;
        Assert.Equal(original, (await next.GetOperationStatusAsync(id)).Result);
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task The_lookup_deadline_and_cancellation_include_time_queued_for_the_session(bool queued, bool cancel)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var timeout = TimeSpan.FromSeconds(3);
        await using var master = await OpenAsync(provider, time, attempt: timeout);
        var result = await master.Set("Piece").DeleteAsync(1L);
        using var held = new HeldEngineCallback();
        using var caller = new CancellationTokenSource();
        Task? blocker = null;
        if (queued)
        {
            provider.Committing = _ => held.HoldAsync();
            blocker = master.Set("Piece").DeleteAsync(2L).AsTask();
            await held.ReachedAsync(blocker);
        }
        else
        {
            provider.LookingUp = token => held.HoldAsync().WaitAsync(token);
        }

        var lookup = master.GetOperationStatusAsync(result.OperationId, caller.Token).AsTask();
        if (!queued)
        {
            await held.ReachedAsync(lookup);
        }

        Assert.False(lookup.IsCompleted);
        if (cancel)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup.WaitAsync(Bound));
        }
        else
        {
            time.Advance(timeout);
            time.DeliverDueTimers();
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await lookup.WaitAsync(Bound)).State);
        }

        Assert.False(held.HasContinued);
        held.Release();
        if (blocker is not null)
        {
            await blocker.WaitAsync(Bound);
            Assert.DoesNotContain(result.OperationId, provider.Lookups);
        }

        provider.LookingUp = null;
        Assert.Equal(result, (await master.GetOperationStatusAsync(result.OperationId)).Result);
    }
}
