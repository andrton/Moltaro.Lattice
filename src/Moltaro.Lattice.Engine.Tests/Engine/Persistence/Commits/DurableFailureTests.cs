using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Commits;

public sealed class DurableFailureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_commit_on_a_store_another_master_took_ends_the_write_and_a_retry_after_reopen_executes_or_replays_it_exactly_once(
        bool lostReply)
    {
        var provider = new ControlledProvider();
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, capture: value => id = value);

        // Another master has taken the store, so the master cannot settle a lost reply itself.
        provider.Confirming = _ => Task.FromResult(false);
        using var caller = new CancellationTokenSource();
        var code = lostReply ? LatticeErrorEnum.IndeterminateOutcome : LatticeErrorEnum.Unavailable;
        void Fail()
        {
            caller.Cancel();
            throw new LatticeException(code, "Persistence transition failed.");
        }

        if (lostReply)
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

        // A definite rollback leaves the master Ready; a lost reply it cannot settle faults it.
        Assert.Equal(lostReply ? LatticeDatabaseStateEnum.Faulted : LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(0UL, clock.Sequence);
        Assert.Single(provider.Commits);
        Assert.Equal(lostReply ? 1 : 0, provider.Journal.Count);
        Assert.Equal(lostReply, provider.Receipts.ContainsKey(id));
        await master.CloseAsync();

        provider.Committing = null;
        provider.Committed = null;
        await using var reopened = await OpenAsync(provider);
        var status = await reopened.GetOperationStatusAsync(id);
        Assert.Equal(lostReply ? LatticeOperationStateEnum.Committed : LatticeOperationStateEnum.Unknown, status.State);
        var pieces = reopened.Set<PieceSchema.Piece>();
        Assert.Equal(lostReply, pieces.Get(1L) is not null);
        var result = await pieces.InsertAsync(piece, id);
        Assert.Equal(id, result.OperationId);
        Assert.Equal(1UL, result.Position.Sequence);
        Assert.True(result.Changed);
        Assert.Equal(result, await pieces.InsertAsync(piece, id));
        Assert.Single(provider.Journal);
        Assert.Equal(lostReply ? 1 : 2, provider.Commits.Count);
    }

    // Its provider says at its token that it did not commit, which counts for nothing by then: the store is asked.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task A_commit_is_given_up_exactly_after_the_attempt_timeout_and_the_group_is_sent_again_once_the_store_does_not_have_it()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var id = default(LatticeOperationId);
        var timeout = TimeSpan.FromSeconds(3);
        await using var master = await OpenAsync(provider, time, value => id = value, attempt: timeout);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Committing = token =>
        {
            provider.Committing = null;
            entered.SetResult(token);
            return Task.Delay(Bound, token);
        };

        var write = master.Set("Piece").DeleteAsync(1L).AsTask();
        var deadline = await entered.Task.WaitAsync(Bound);
        time.Advance(timeout - TimeSpan.FromTicks(1));
        time.DeliverDueTimers();
        Assert.False(deadline.IsCancellationRequested);
        time.Advance(TimeSpan.FromTicks(1));
        time.DeliverDueTimers();
        Assert.True(deadline.IsCancellationRequested);
        Assert.Equal(id, (await write.WaitAsync(Bound)).OperationId);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Single(provider.Journal);
        Assert.True(provider.Receipts.ContainsKey(id));
    }

    [Fact]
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
        await FailureAsync(next.Set("Piece").DeleteAsync(1L, id).AsTask(),
            LatticeErrorEnum.Unavailable, id);
        var unused = new LatticeOperationId(id.History, id.Generation, Guid.NewGuid());
        await FailureAsync(next.Set("Piece").DeleteAsync(1L, unused).AsTask(),
            LatticeErrorEnum.Unavailable, unused);
        Assert.Single(provider.Receipts);
        Assert.Single(provider.Commits);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, next.State);
        provider.LookingUp = null;
        Assert.Equal(original, (await next.GetOperationStatusAsync(id)).Result);
    }

    [Theory]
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
        var result = await master.Set("Piece").DeleteAsync(1L).AsTask().WaitAsync(Bound);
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
        Assert.Equal(result, (await master.GetOperationStatusAsync(result.OperationId).AsTask().WaitAsync(Bound)).Result);
    }
}
