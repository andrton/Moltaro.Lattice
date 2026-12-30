using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Locks.LockPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Locks;

public sealed class ForwardedLockSettlementTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_finished_later_write_cannot_hide_an_earlier_active_write_at_release_or_disconnect(bool end)
    {
        await using var master = await OpenAsync(new ControlledTime());
        var owner = await OwnerAsync(master);
        Assert.Equal(LockReplyKindEnum.Granted, (await owner.AcceptAsync(Acquire(2, "other"))).Kind);
        var first = new ForwardedDelete(master).Origin;
        Assert.True(owner.TryRegister(first));
        var release = owner.AcceptAsync(Release(1)).AsTask();

        var later = new ForwardedDelete(master, key: 2).Origin;
        Assert.True(owner.TryRegister(later));
        later.ReleaseInput();
        Task<LockReply>? second = null;
        if (end)
        {
            owner.End();
        }
        else
        {
            second = owner.AcceptAsync(Release(2)).AsTask();
            Assert.False(second.IsCompleted);
        }

        Assert.False(release.IsCompleted);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("other"));
        first.ReleaseInput();
        Assert.Equal(Retired(1), await release.WaitAsync(Bound));
        if (second is not null)
        {
            Assert.Equal(Retired(2), await second.WaitAsync(Bound));
        }

        await using var granted = await master.Locks.AcquireExclusiveAsync("other", Bound).AsTask().WaitAsync(Bound);
        owner.End();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Releasing_after_all_writes_settle_is_immediate_and_new_writes_delay_only_the_next_release(bool observe)
    {
        await using var master = await OpenAsync(new ControlledTime());
        var owner = await OwnerAsync(master);
        var done = new ForwardedDelete(master).Origin;
        Assert.True(owner.TryRegister(done));
        var settlement = observe ? done.Attempt!.Settlement : null;
        done.ReleaseInput();
        var release = owner.AcceptAsync(Release(1)).AsTask();
        await using (var next = await master.Locks.AcquireExclusiveAsync("team", TimeSpan.Zero))
        {
            Assert.Equal(Retired(1), await release.WaitAsync(Bound));
        }

        Assert.Equal(LockReplyKindEnum.Granted, (await owner.AcceptAsync(Acquire(2))).Kind);
        var later = new ForwardedDelete(master, key: 2).Origin;
        Assert.True(owner.TryRegister(later));
        var second = owner.AcceptAsync(Release(2)).AsTask();
        if (settlement is not null)
        {
            Assert.True(settlement.IsCompletedSuccessfully);
        }

        Assert.False(second.IsCompleted);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("team"));
        later.ReleaseInput();
        Assert.Equal(Retired(2), await second.WaitAsync(Bound));
        owner.End();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Disconnect_covers_a_complete_request_even_before_admission_and_through_publication(
        bool batch, bool beforeAdmission)
    {
        var storage = new HeldPersistence(holding: false);
        await using var master = await OpenAsync(new ControlledTime(), storage: storage);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        await pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask().WaitAsync(Bound);
        var before = master.Position;
        storage.Hold();
        try
        {
            var owner = await OwnerAsync(master);
            var attempt = new ForwardedDelete(master, batch: batch);
            Assert.True(owner.TryRegister(attempt.Origin));
            if (beforeAdmission)
            {
                owner.End();
            }

            var rival = Connect(master);
            var waiting = rival.AcceptAsync(Acquire(1, timeout: Bound)).AsTask();
            Assert.False(waiting.IsCompleted);
            attempt.Forward();
            var commit = await storage.NextAsync();
            owner.End();
            Assert.False(waiting.IsCompleted);
            Assert.Equal(before, master.Position);
            Assert.Null(await master.Locks.TryAcquireSharedAsync("team"));
            Assert.NotNull(pieces.Get(1L));
            await using var other = await master.Locks.AcquireExclusiveAsync("independent", TimeSpan.Zero);

            commit.Release();
            var granted = await waiting.WaitAsync(Bound);
            Assert.Equal(LockReplyKindEnum.Granted, granted.Kind);
            Assert.Null(pieces.Get(1L));
            Assert.Equal(batch, pieces.Get(2L) is null);
            Assert.Equal(master.Position, granted.Position);
            Assert.Equal(before.Sequence + 1, granted.Position.Sequence);
            var reply = await attempt.ReplyAsync();
            Assert.Null(reply.Refusal);
            Assert.Equal(reply.Result.Position, granted.Position);
            rival.End();
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task The_connection_cutoff_refuses_or_covers_each_registration_racing_the_end()
    {
        await using var master = await OpenAsync(new ControlledTime());
        for (var index = 0; index < 32; index++)
        {
            var owner = await OwnerAsync(master);
            var attempt = new ForwardedDelete(master);
            var rival = master.Locks.AcquireSharedAsync("team", Bound).AsTask();
            var accepted = false;
            Parallel.Invoke(owner.End, () => accepted = owner.TryRegister(attempt.Origin));
            var late = new ForwardedDelete(master);
            Assert.False(owner.TryRegister(late.Origin));
            late.Origin.ReleaseInput();
            if (accepted)
            {
                Assert.False(rival.IsCompleted);
            }

            attempt.Origin.Refuse(new ObjectDisposedException("receiver"));
            var reply = await attempt.ReplyAsync();
            Assert.Equal(LatticeErrorEnum.Unavailable, reply.Refusal!.Error);
            await using var next = await rival.WaitAsync(Bound);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_live_release_covers_only_earlier_attempts_but_ending_with_a_grant_still_held_covers_all(bool end)
    {
        await using var master = await OpenAsync(new ControlledTime());
        var owner = await OwnerAsync(master);
        var earlier = new ForwardedDelete(master);
        Assert.True(owner.TryRegister(earlier.Origin));
        var release = owner.AcceptAsync(Release(1)).AsTask();
        var repeated = owner.AcceptAsync(Release(1)).AsTask();
        Assert.False(release.IsCompleted);
        Assert.False(repeated.IsCompleted);
        var later = new ForwardedDelete(master, key: 2);
        Assert.True(owner.TryRegister(later.Origin));
        var outsider = Connect(master);
        var unrelated = new ForwardedDelete(master, key: 3);
        Assert.True(outsider.TryRegister(unrelated.Origin));
        var rival = master.Locks.AcquireSharedAsync("team", Bound).AsTask();
        if (end)
        {
            owner.End();
        }

        Assert.False(rival.IsCompleted);
        earlier.Forward();
        Assert.Null((await earlier.ReplyAsync()).Refusal);
        if (end)
        {
            Assert.False(rival.IsCompleted);
            Assert.Null(await master.Locks.TryAcquireSharedAsync("team"));
            later.Forward();
            Assert.Null((await later.ReplyAsync()).Refusal);
        }
        else
        {
            Assert.Equal(Retired(1), await release.WaitAsync(Bound));
            Assert.Equal(Retired(1), await repeated.WaitAsync(Bound));
        }

        await using var granted = await rival.WaitAsync(Bound);
        if (!end)
        {
            later.Forward();
            Assert.Null((await later.ReplyAsync()).Refusal);
        }

        unrelated.Origin.Refuse(new ObjectDisposedException("unrelated"));
        owner.End();
        outsider.End();
        await Task.WhenAll(release, repeated).WaitAsync(Bound);
    }

    [Fact]
    public async Task Refusing_a_later_attempt_cannot_stand_in_for_an_earlier_outstanding_write()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var owner = await OwnerAsync(master);
        var earlier = new ForwardedDelete(master);
        Assert.True(owner.TryRegister(earlier.Origin));
        var release = owner.AcceptAsync(Release(1)).AsTask();
        var rival = Connect(master);
        var waiting = rival.AcceptAsync(Acquire(1, timeout: Bound)).AsTask();
        Assert.False(release.IsCompleted);
        Assert.False(waiting.IsCompleted);

        var later = new ForwardedDelete(master, key: 2);
        Assert.True(owner.TryRegister(later.Origin));
        later.Origin.Refuse(new ObjectDisposedException("later"));
        Assert.Equal(LatticeErrorEnum.Unavailable, (await later.ReplyAsync()).Refusal!.Error);
        Assert.False(release.IsCompleted);
        Assert.False(waiting.IsCompleted);
        Assert.Null(await master.Locks.TryAcquireSharedAsync("team"));

        earlier.Forward();
        var published = await earlier.ReplyAsync();
        Assert.Null(published.Refusal);
        Assert.Equal(Retired(1), await release.WaitAsync(Bound));
        Assert.Equal(new LockReply(LockReplyKindEnum.Granted, 1, published.Result.Position),
            await waiting.WaitAsync(Bound));
        rival.End();
        owner.End();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replaying_a_completed_write_releases_its_input_without_delaying_the_next_grant(bool durable)
    {
        var time = new ControlledTime();
        await using var master = durable
            ? await DurableMaster.OpenAsync(new ControlledProvider(), time)
            : await OpenAsync(time);
        var owner = await OwnerAsync(master);
        var original = new ForwardedDelete(master);
        Assert.True(owner.TryRegister(original.Origin));
        original.Forward();
        var published = await original.ReplyAsync();
        Assert.Null(published.Refusal);
        Assert.False(published.Replay);

        var retry = new ForwardedDelete(master, id: original.Origin.Operation.Id);
        Assert.True(owner.TryRegister(retry.Origin));
        retry.Forward();
        var replay = await retry.ReplyAsync();
        Assert.Null(replay.Refusal);
        Assert.True(replay.Replay);
        Assert.Equal(published.Result, replay.Result);
        Assert.Equal(Retired(1), await owner.AcceptAsync(Release(1)).AsTask().WaitAsync(Bound));

        await using var granted = await master.Locks.AcquireExclusiveAsync("team", TimeSpan.Zero);
        Assert.Equal(published.Result.Position, master.Position);
        owner.End();
    }

    [Fact]
    public async Task A_request_waiting_for_a_real_admission_slot_is_still_covered_after_disconnect()
    {
        var provider = new ControlledProvider();
        await using var master = await DurableMaster.OpenAsync(provider);
        using var held = new HeldEngineCallback();
        var earlier = await DurableMaster.FillAsync(master, provider, held);
        var owner = await OwnerAsync(master);
        var attempt = new ForwardedDelete(master, key: earlier.Length + 1);
        Assert.True(owner.TryRegister(attempt.Origin));
        attempt.Forward();
        owner.End();
        var rival = Connect(master);
        var waiting = rival.AcceptAsync(Acquire(1, timeout: Bound)).AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.False(attempt.Origin.Replies.HasReplies);
        Assert.DoesNotContain(attempt.Origin.Operation.Id, provider.Commits.SelectMany(group => group));
        held.Release();
        await Task.WhenAll(earlier).WaitAsync(Bound);
        var reply = await attempt.ReplyAsync();
        Assert.Null(reply.Refusal);
        var grant = await waiting.WaitAsync(Bound);
        Assert.Equal(LockReplyKindEnum.Granted, grant.Kind);
        Assert.True(grant.Position.Sequence >= reply.Result.Position.Sequence);
        rival.End();
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    public async Task A_registered_repeat_outlives_its_own_input_until_the_original_settles(
        bool durable, bool differentFingerprint, bool end, bool releaseAfterTimeout)
    {
        var time = new ControlledTime();
        var storage = new HeldPersistence();
        var provider = new ControlledProvider();
        var deadline = new LatticeDatabaseOptions().OperationAdmissionTimeout;

        // A retention longer than the deadline the clock passes, so the receipt counted at the end is not yet retired.
        await using var master = durable
            ? await DurableMaster.OpenAsync(provider, time, retention: TimeSpan.FromHours(1))
            : await OpenAsync(time, storage: storage, timeout: deadline);
        using var commit = new HeldEngineCallback();
        provider.Committing = _ => commit.HoldAsync();
        try
        {
            var originalConnection = Connect(master);
            var original = new ForwardedDelete(master);
            Assert.True(originalConnection.TryRegister(original.Origin));
            original.Forward();
            if (durable)
            {
                await commit.ReachedAsync();
            }
            else
            {
                await storage.NextAsync();
            }

            var owner = await OwnerAsync(master);
            var retry = new ForwardedDelete(master, key: differentFingerprint ? 2 : 1, id: original.Origin.Operation.Id);
            Assert.True(owner.TryRegister(retry.Origin));
            Task<LockReply>? release = null;
            if (end)
            {
                owner.End();
            }
            else if (!releaseAfterTimeout)
            {
                release = owner.AcceptAsync(Release(1)).AsTask();
                Assert.False(release.IsCompleted);
            }

            // The attempt is covered before the coordinator discovers the join.
            var rival = Connect(master);
            var waiting = rival.AcceptAsync(Acquire(1, timeout: TimeSpan.FromDays(1))).AsTask();
            Assert.False(waiting.IsCompleted);
            retry.Forward();
            time.Advance(deadline);
            time.DeliverDueTimers();
            var refused = await retry.ReplyAsync();
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, refused.Refusal!.Error);
            Assert.Equal(original.Origin.Operation.Id, refused.Refusal.OperationId);
            Assert.False(original.Origin.Replies.HasReplies);
            if (releaseAfterTimeout)
            {
                release = owner.AcceptAsync(Release(1)).AsTask();
            }

            Assert.False(waiting.IsCompleted);
            Assert.Null(await master.Locks.TryAcquireSharedAsync("team"));
            if (release is not null)
            {
                Assert.False(release.IsCompleted);
            }

            var independent = Connect(master);
            Assert.Equal(LockReplyKindEnum.Granted, (await independent.AcceptAsync(Acquire(1, "other"))).Kind);
            Assert.Equal(Retired(1), await independent.AcceptAsync(Release(1)).AsTask().WaitAsync(Bound));
            independent.End();
            commit.Release();
            storage.ReleaseAll();
            var after = await waiting.WaitAsync(Bound);
            var published = await original.ReplyAsync();
            Assert.Null(published.Refusal);
            Assert.Equal(new LockReply(LockReplyKindEnum.Granted, 1, published.Result.Position), after);
            Assert.Equal(1UL, after.Position.Sequence);
            if (release is not null)
            {
                Assert.Equal(Retired(1), await release.WaitAsync(Bound));
            }

            if (durable)
            {
                Assert.Single(provider.Journal);
                Assert.Single(provider.Receipts);
            }
            else
            {
                Assert.Single(storage.Commits);
            }

            rival.End();
            owner.End();
            originalConnection.End();
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_durable_commit_must_publish_and_a_definite_rollback_needs_no_phantom_position(bool rollback)
    {
        var provider = new ControlledProvider();
        await using var master = await DurableMaster.OpenAsync(provider);
        using var held = new HeldEngineCallback();
        if (rollback)
        {
            provider.Committing = async _ =>
            {
                await held.HoldAsync();
                throw new LatticeException(LatticeErrorEnum.Unavailable, "Rolled back.");
            };
        }
        else
        {
            provider.Committed = held.Hold;
        }

        var owner = await OwnerAsync(master);
        var attempt = new ForwardedDelete(master);
        Assert.True(owner.TryRegister(attempt.Origin));
        var before = master.Position;
        attempt.Forward();
        await held.ReachedAsync();
        owner.End();
        var rival = Connect(master);
        var waiting = rival.AcceptAsync(Acquire(1, timeout: Bound)).AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.Equal(before, master.Position);
        Assert.False(attempt.Origin.Replies.HasReplies);
        Assert.Equal(!rollback, provider.Receipts.ContainsKey(attempt.Origin.Operation.Id));
        held.Release();

        var grant = await waiting.WaitAsync(Bound);
        Assert.Equal(LockReplyKindEnum.Granted, grant.Kind);
        var reply = await attempt.ReplyAsync();
        Assert.Equal(rollback, reply.Refusal is not null);
        Assert.Equal(rollback ? before : reply.Result.Position, grant.Position);
        Assert.Equal(master.Position, grant.Position);
        rival.End();
    }

    [Fact]
    public async Task An_uncertain_local_repeat_does_not_hold_a_remote_owners_grant()
    {
        var storage = new HeldPersistence();
        var time = new ControlledTime();
        var id = default(LatticeOperationId);
        var timeout = TimeSpan.FromSeconds(2);
        await using var master = await OpenAsync(time, captured => id = captured, storage, timeout: timeout);
        try
        {
            var owner = await OwnerAsync(master);
            var pieces = master.Set("Piece");
            var writing = pieces.DeleteAsync(1L).AsTask();
            await storage.NextAsync();
            var repeat = pieces.DeleteAsync(1L, id).AsTask();
            time.Advance(timeout);
            time.DeliverDueTimers();
            await ErrorAsync(repeat, LatticeErrorEnum.IndeterminateOutcome);

            var release = owner.AcceptAsync(Release(1)).AsTask();
            Assert.Equal(Retired(1), await release.WaitAsync(Bound));
            await using var next = await master.Locks.AcquireSharedAsync("team", TimeSpan.Zero);
            Assert.False(writing.IsCompleted);
            storage.ReleaseAll();
            await writing.WaitAsync(Bound);
            owner.End();
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task A_faulted_master_cannot_transfer_an_outstanding_grant()
    {
        await using var master = await OpenAsync(new ControlledTime());
        var owner = await OwnerAsync(master);
        var rival = Connect(master);
        var waiting = rival.AcceptAsync(Acquire(1, timeout: Bound)).AsTask();
        await MasterFault.FaultAsync(master, id: 1);
        owner.End();
        Assert.Equal(LockReplyKindEnum.Unavailable, (await waiting.WaitAsync(Bound)).Kind);
        Assert.Equal(LockReplyKindEnum.Unavailable, (await rival.AcceptAsync(Acquire(2))).Kind);
        rival.End();
    }

    private static async Task<MasterLockConnection> OwnerAsync(EngineDatabase master)
    {
        var connection = Connect(master);
        Assert.Equal(LockReplyKindEnum.Granted, (await connection.AcceptAsync(Acquire(1))).Kind);
        return connection;
    }
}
