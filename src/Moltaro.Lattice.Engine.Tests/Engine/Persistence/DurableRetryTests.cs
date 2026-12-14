using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableRetryTests
{
    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reopening_preserves_ordered_command_results_and_retry_does_not_repeat_an_append(bool typed)
    {
        var provider = new ControlledProvider();
        await using var master = await LatticeDatabase.OpenAsync(provider.Options(UpdateSchema.Schema));
        await master.Set<UpdateItem>().InsertAsync(UpdateSchema.Item("ada"));
        var edit = typed ? master.Set<UpdateItem>().CreateUpdate("ada") : master.Set("Item").CreateUpdate("ada");
        edit.SetAdd("Tags", "MEMBER");
        edit.ListAppend("Scores", (short)30);
        var original = await edit.CommitAsync();
        var later = await master.Set<UpdateItem>().InsertAsync(UpdateSchema.Item("eve"));
        await master.CloseAsync();

        await using var next = await LatticeDatabase.OpenAsync(provider.Options(UpdateSchema.Schema));
        var status = await next.GetOperationStatusAsync(original.OperationId);
        Assert.Equal(original, status.Result);
        Assert.Equal([false, true], status.CommandChanges);
        if (status.CommandChanges is IList<bool> commands)
        {
            Assert.Throws<NotSupportedException>(() => commands[0] = true);
        }

        var retry = LatticeSession.ForRetry(original.OperationId, new LatticeSession(later.Position));
        var items = next.Set<UpdateItem>();
        var changed = items.CreateUpdate("ada");
        changed.SetAdd("Tags", "MEMBER");
        changed.ListAppend("Scores", 30);
        await FailureAsync(changed.CommitAsync(retry).AsTask(), LatticeErrorEnum.OperationConflict, original.OperationId);
        var same = typed ? next.Set("Item").CreateUpdate("ada") : items.CreateUpdate("ada");
        var added = same.SetAdd("Tags", "MEMBER");
        var appended = same.ListAppend("Scores", (short)30);
        Assert.Equal(original, await same.CommitAsync(retry));
        Assert.False(added.Changed);
        Assert.True(appended.Changed);
        Assert.Equal([10, 20, 30], items.Get("ada")!.Scores);
        Assert.Equal(later.Position, retry.MinPosition);
        Assert.Equal(later.Position, next.Position);
        Assert.Equal([false, true], (await next.GetOperationStatusAsync(original.OperationId)).CommandChanges);
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rejected_batch_keeps_the_failing_member_after_the_conflict_disappears(bool typed)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 3));
        using var original = Batch(master);
        var failure = await Assert.ThrowsAsync<LatticeException>(() => original.CommitAsync().AsTask());
        Assert.Equal(LatticeErrorEnum.DuplicateKey, failure.Error);
        Assert.Equal(1, failure.OperationIndex);
        var id = Assert.IsType<LatticeOperationId>(failure.OperationId);
        Assert.Equal(LatticeOperationStateEnum.Rejected, provider.Receipts[id].State);
        Assert.Null(provider.Receipts[id].Sequence);
        Assert.Equal(first.Position, master.Position);
        Assert.Equal(1L, provider.Head.LastRootId);
        Assert.Single(provider.Journal);
        Assert.Null(master.Set("Piece").Get(2L));
        var removed = await master.Set("Piece").DeleteAsync(1L);
        await master.CloseAsync();

        await using var next = await OpenAsync(provider);
        var status = await next.GetOperationStatusAsync(id);
        Assert.Equal(LatticeOperationStateEnum.Rejected, status.State);
        Assert.Equal(failure.OperationIndex, status.OperationIndex);
        Assert.Equal(failure.Error, status.Error);
        Assert.Null(status.CommandChanges);
        Assert.Null(status.Result);
        using var retry = Batch(next);
        var repeated = await FailureAsync(retry.CommitAsync(LatticeSession.ForRetry(id)).AsTask(), failure.Error, id);
        Assert.Equal(failure.OperationIndex, repeated.OperationIndex);
        Assert.Equal(failure.AttemptedKey, repeated.AttemptedKey);
        Assert.Empty(next.Set("Piece").Enumerate());
        Assert.Equal(removed.Position, next.Position);
        Assert.Equal(3, provider.Commits.Count);

        ILatticeWriteBatch Batch(EngineDatabase node)
        {
            var batch = node.CreateWriteBatch();
            foreach (var key in new[] { 2L, 1L })
            {
                if (typed)
                {
                    batch.Insert(PieceSchema.Of(key, 5));
                }
                else
                {
                    batch.Insert(PieceSchema.RecordOf(node.Set("Piece").EntityType, key, 5));
                }
            }

            return batch;
        }
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_of_a_committed_no_op_cannot_remove_a_later_insert(bool typed)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var absent = typed ? await master.Set<PieceSchema.Piece>().DeleteAsync(1L) : await master.Set("Piece").DeleteAsync(1L);
        Assert.False(absent.Changed);
        Assert.Equal(1UL, absent.Position.Sequence);
        Assert.Equal(absent.OperationId, Assert.Single(provider.Journal).OperationId);
        var inserted = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 7));
        await master.CloseAsync();

        await using var next = await OpenAsync(provider);
        var retry = LatticeSession.ForRetry(absent.OperationId);
        var result = typed ? await next.Set<PieceSchema.Piece>().DeleteAsync(1L, retry) : await next.Set("Piece").DeleteAsync(1L, retry);
        Assert.Equal(absent, result);
        Assert.Equal(absent.Position, retry.MinPosition);
        Assert.Equal(inserted.Position, next.Position);
        Assert.Equal(7, next.Set<PieceSchema.Piece>().Get(1L)!.Name.Length);
        Assert.Equal(2, provider.Commits.Count);
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task A_session_ahead_of_a_reopened_master_times_out_instead_of_reading_the_old_value()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 7));
        await master.CloseAsync();

        var time = new ControlledTime();
        await using var next = await OpenAsync(provider, time);
        var future = new LatticePosition(first.Position.History, first.Position.Sequence + 1);
        var session = new LatticeSession(future) { SynchronizationTimeout = TimeSpan.FromSeconds(1) };
        var pieces = next.Set<PieceSchema.Piece>();
        var read = pieces.GetAsync(1L, session).AsTask();
        var repeat = pieces.InsertAsync(PieceSchema.Of(1, 7), LatticeSession.ForRetry(first.OperationId, session)).AsTask();
        Assert.False(read.IsCompleted);
        Assert.False(repeat.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        time.DeliverDueTimers();
        foreach (var operation in new Task[] { read, repeat })
        {
            var failure = await Assert.ThrowsAsync<LatticeException>(() => operation.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
        }

        Assert.Single(provider.Journal);
        Assert.Equal(future, (await pieces.ReplaceAsync(PieceSchema.Of(1, 9))).Position);
        Assert.Equal(9, (await pieces.GetAsync(1L, session)).Entity!.Name.Length);
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task The_unique_index_and_attempted_key_survive_a_reopen_and_release_of_the_claim()
    {
        var provider = new ControlledProvider();
        await using var master = await LatticeDatabase.OpenAsync(provider.Options(UpdateSchema.Schema));
        var items = master.Set<UpdateItem>();
        await items.InsertAsync(UpdateSchema.Item("ada"));
        var conflicting = UpdateSchema.Item("eve");
        conflicting.Login = "Ada";
        var refusal = await Assert.ThrowsAsync<LatticeException>(() => items.InsertAsync(conflicting).AsTask());
        Assert.Equal(LatticeErrorEnum.UniqueConstraintViolation, refusal.Error);
        var id = Assert.IsType<LatticeOperationId>(refusal.OperationId);
        await items.DeleteAsync("ada");
        await master.CloseAsync();

        await using var next = await LatticeDatabase.OpenAsync(provider.Options(UpdateSchema.Schema));
        var status = await next.GetOperationStatusAsync(id);
        Assert.Equal("ByLogin", status.IndexName);
        var repeat = next.Set<UpdateItem>().InsertAsync(conflicting, LatticeSession.ForRetry(id)).AsTask();
        var error = await FailureAsync(repeat, refusal.Error, id);
        Assert.Equal("ByLogin", error.IndexName);
        Assert.Equal(refusal.AttemptedKey, error.AttemptedKey);
        Assert.Empty(next.Set("Item").Enumerate());
        Assert.Equal(2, provider.Journal.Count);
    }
}
