using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

public sealed class ForwardedRetryTests
{
    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task Same_id_on_two_children_joins_one_commit_and_status_can_see_the_pending_write()
    {
        var storage = new HeldPersistence();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            SilenceTime = new ControlledTime(),
            Persistence = storage,
        });
        var id = default(LatticeOperationId);
        await using var sending = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
            OperationSubmitting = operation => id = operation,
        }, new EngineTestInputs { DeliveryTime = new ControlledTime() });
        await using var other = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { DeliveryTime = new ControlledTime() });
        var first = sending.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(4, 8)).AsTask();
        Task<LatticeWriteResult> duplicate;
        try
        {
            await storage.NextAsync();
            Assert.True(id.IsValid);
            var records = other.Set("Piece");
            duplicate = records.InsertAsync(PieceSchema.RecordOf(records.EntityType, 4, 8), LatticeSession.ForRetry(id)).AsTask();
            // This child sent the repeat before asking for status on the same connection.
            Assert.Equal(LatticeOperationStateEnum.Pending, (await other.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
            Assert.False(duplicate.IsCompleted);
            Assert.False(first.IsCompleted);
        }
        finally
        {
            storage.ReleaseAll();
        }

        var committed = await first.WaitAsync(Bound);
        Assert.Equal(id, committed.OperationId);
        Assert.Equal(committed, await duplicate.WaitAsync(Bound));
        Assert.Equal(committed.Position, other.Position);
        Assert.Single(storage.Commits);
    }

    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task Repeating_a_lost_delete_waits_for_the_later_creation_but_returns_the_original_absence()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, FrozenMaster());
        var id = await LoseReplyAsync(master, child => child.Set<PieceSchema.Piece>().DeleteAsync(1L));
        var absent = master.Position;
        Assert.Null(master.Set("Piece").Get(1L));

        var local = new ControlledTime();
        var hold = new DelayedTransaction();
        await using var relay = FrameRelay.Start(master.ListenUri!, hold.PassReplies);
        await using var connected = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { PositionWaitTime = local });
        Assert.Equal(absent, connected.Position);
        var created = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        var session = new LatticeSession(created.Position) { SynchronizationTimeout = Interval };
        var records = connected.Set("Piece");
        var first = records.DeleteAsync(1L, LatticeSession.ForRetry(id, session)).AsTask();
        await AwaitApplicationAsync(local, first);
        local.Advance(Interval);
        Assert.Equal(1, local.DeliverDueTimers());
        var failure = await Assert.ThrowsAsync<LatticeException>(() => first.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
        Assert.Equal(id, failure.OperationId);
        Assert.Equal(absent, failure.CommittedPosition);
        Assert.Equal(created.Position, session.MinPosition);

        var retry = records.DeleteAsync(1L, LatticeSession.ForRetry(id, session)).AsTask();
        await AwaitApplicationAsync(local, retry);
        Assert.Equal(absent, connected.Position);
        Assert.Null(records.Get(1L));
        hold.Release();
        await connected.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
        var result = await retry.WaitAsync(Bound);
        Assert.Equal(id, result.OperationId);
        Assert.False(result.Changed);
        Assert.Equal(absent, result.Position);
        Assert.Equal(created.Position, session.MinPosition);
        Assert.Equal(created.Position, connected.Position);
        Assert.Equal(created.Position, master.Position);
        Assert.NotNull(records.Get(1L));
        Assert.NotNull(master.Set("Piece").Get(1L));
    }

    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task A_mixed_batch_replay_keeps_its_position_and_every_outcome_while_the_receipt_expires()
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(UpdateSchema.Schema, FrozenMaster(time));
        var original = await master.Set<UpdateItem>().InsertAsync(UpdateSchema.Item("ada"));
        var hold = new DelayedTransaction();
        await using var relay = FrameRelay.Start(master.ListenUri!, hold.PassReplies);
        var local = new ControlledTime();
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { PositionWaitTime = local });
        var id = await LoseReplyAsync(master, sending => Batch(sending, out _, out _).CommitAsync());
        var committed = master.Position;
        Assert.Equal(original.Position.Sequence + 1, committed.Sequence);

        var known = await child.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Committed, known.State);
        Assert.Equal(committed, known.Result?.Position);
        Assert.Equal([false, true], known.CommandChanges);
        Assert.Equal(original.Position, child.Position);
        Assert.Null(child.Set("Item").Get("bob"));

        using var repeat = Batch(child, out var existing, out var added);
        var writing = repeat.CommitAsync(LatticeSession.ForRetry(id)).AsTask();
        await AwaitApplicationAsync(local, writing);
        Assert.Throws<InvalidOperationException>(() => added.Changed);
        time.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(LatticeOperationStateEnum.Expired, (await child.GetOperationStatusAsync(id)).State);
        Assert.False(writing.IsCompleted);
        hold.Release();
        await child.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
        var result = await writing.WaitAsync(Bound);
        Assert.Equal(id, result.OperationId);
        Assert.Equal(committed, result.Position);
        Assert.Equal(committed, master.Position);
        Assert.Equal(committed, child.Position);
        Assert.False(existing.Changed);
        Assert.True(added.Changed);
        Assert.NotNull(child.Set("Item").Get("bob"));

        static ILatticeWriteBatch Batch(EngineDatabase database, out LatticeCommandResult existing, out LatticeCommandResult added)
        {
            var batch = database.CreateWriteBatch();
            batch.Insert(UpdateSchema.Item("bob"));
            var update = database.Set("Item").CreateUpdate("ada");
            existing = update.SetAdd("Tags", "member");
            added = update.SetAdd("Tags", "guest");
            batch.Update(update);
            return batch;
        }
    }

    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_status_answer_decided_at_or_after_its_deadline_stays_unknown(int offset)
    {
        var delivery = new ControlledTime();
        using var held = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, FrozenMaster());
        var result = await master.Set("Piece").DeleteAsync(4L);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
        {
            DeliveryTime = delivery,
            BeforeChildEvidenceDecision = _ => held.Hold(),
        });
        var status = child.GetOperationStatusAsync(result.OperationId).AsTask();
        using (held)
        {
            await held.ReachedAsync(status);
            delivery.Advance(Interval + TimeSpan.FromTicks(offset));
        }

        var answer = await status.WaitAsync(Bound);
        if (offset < 0)
        {
            Assert.Equal(LatticeOperationStateEnum.Committed, answer.State);
            Assert.Equal(result.Position, answer.Result?.Position);
            Assert.Equal(result.OperationId, answer.Result?.OperationId);
        }
        else
        {
            Assert.Equal(LatticeOperationStateEnum.Unknown, answer.State);
            await child.FollowingTask!.WaitAsync(Bound);
            Assert.Null(answer.Result);
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await child.GetOperationStatusAsync(result.OperationId)).State);
        }
    }

    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_for_another_operation_cannot_establish_a_replay_or_a_status(bool status)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, FrozenMaster());
        var original = await master.Set("Piece").DeleteAsync(4L);
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != FrameKindEnum.WriteReply)
            {
                return [frame];
            }

            var body = ForwardPayload.BodyOf([frame]);
            // Past the reply tag, history and generation, change only the UUID.
            body[1 + sizeof(ulong) + sizeof(long)] ^= 1;
            return ForwardPayload.Frames(frame.Kind, frame.CorrelationId, frame.StreamSequence, body);
        });
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);
        if (status)
        {
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await child.GetOperationStatusAsync(original.OperationId)).State);
        }
        else
        {
            var retry = child.Set("Piece").DeleteAsync(4L, LatticeSession.ForRetry(original.OperationId)).AsTask();
            await ExpectFailureAsync(retry, LatticeErrorEnum.IndeterminateOutcome);
        }

        await relay.ChildEndedAsync();
        Assert.Equal(original.Position, master.Position);
    }

    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task A_connected_child_receives_new_generations_without_a_request_to_issue_each_id()
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, FrozenMaster(time));
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);
        var first = await child.Set("Piece").DeleteAsync(1L);
        time.Advance(TimeSpan.FromMinutes(3));
        var later = await master.Set("Piece").DeleteAsync(2L);
        await Eventually.AtAsync(child, later.Position);
        var next = await child.Set("Piece").DeleteAsync(3L);
        Assert.Equal(later.OperationId.Generation, next.OperationId.Generation);
        Assert.True(next.OperationId.Generation > first.OperationId.Generation);
        Assert.Equal(2, relay.FromChild.Count(frame => frame.Kind == FrameKindEnum.WriteRequest));
    }

    private static EngineTestInputs FrozenMaster(ControlledTime? time = null) =>
        new() { SilenceTime = new ControlledTime(), OperationTime = time ?? new ControlledTime() };

    // Expire the original call while a validated reply is still on its way
    // to the decision. Releasing it must not change the observed outcome.
    private static async Task<LatticeOperationId> LoseReplyAsync(EngineDatabase master, Func<EngineDatabase, ValueTask<LatticeWriteResult>> write)
    {
        var delivery = new ControlledTime();
        using var held = new HeldEngineCallback();
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
        {
            DeliveryTime = delivery,
            BeforeChildEvidenceDecision = _ => held.Hold(),
        });
        var writing = write(child).AsTask();
        LatticeException lost;
        using (held)
        {
            await held.ReachedAsync(writing);
            delivery.Advance(Interval);
            Assert.Equal(1, delivery.DeliverDueTimers());
            lost = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, lost.Error);
            Assert.False(held.HasContinued);
        }

        await child.FollowingTask!.WaitAsync(Bound);
        Assert.Same(lost, await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound)));
        return Assert.IsType<LatticeOperationId>(lost.OperationId);
    }

    private static async Task AwaitApplicationAsync(ControlledTime time, Task writing)
    {
        await Eventually.HoldsAsync(() => time.ArmedTimers == 1 || writing.IsCompleted, "The child did not begin its local wait.");
        Assert.False(writing.IsCompleted);
    }

    // One small transaction. Let replies and generation changes pass it
    // without a gap in stream numbering. One last status call flushes it.
    private sealed class DelayedTransaction
    {
        private WireFrame? _transaction;
        private volatile bool _release;

        public void Release() => _release = true;

        public IEnumerable<WireFrame> PassReplies(WireFrame frame)
        {
            if (frame.Kind == FrameKindEnum.Transaction)
            {
                Assert.Null(_transaction);
                Assert.True(frame.EndsABody);
                _transaction = frame;
                return [];
            }

            if (_transaction is null)
            {
                return [frame];
            }

            if (!_release)
            {
                return [frame.WithStreamSequence(frame.StreamSequence - 1)];
            }

            var transaction = _transaction.WithStreamSequence(frame.StreamSequence - 1);
            _transaction = null;
            return [transaction, frame];
        }
    }
}
