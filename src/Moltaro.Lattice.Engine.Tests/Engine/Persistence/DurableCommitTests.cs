using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableCommitTests
{
    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_last_stored_root_id_can_be_assigned_once_and_overflow_publishes_no_part_of_a_write(bool batch)
    {
        const long previous = long.MaxValue - 1;
        var provider = new ControlledProvider();
        await using var master = EngineDatabase.Create(provider.Options(PieceSchema.Schema),
            new EngineTestInputs { InitialStoredRootId = previous, DisableBackgroundMaintenance = true });
        await master.OpenAsync();
        provider.Head = provider.Head with { LastRootId = previous };
        var parts = master.Parts!;
        var table = parts.Tables.Stored(1);
        var pieces = master.Set<PieceSchema.Piece>();

        if (!batch)
        {
            var last = await pieces.InsertAsync(PieceSchema.Of(1, 4));
            Assert.True(last.Changed);
            Assert.Equal(long.MaxValue, provider.Head.LastRootId);
            Assert.True(table.TryFind(Key(1), out var handle, out _));
            Assert.Equal(long.MaxValue, parts.Roots.Entry(handle).StoredRootId);
        }

        // A two-member batch starts with one ID still available. Its first
        // reservation must not survive the overflow on its second member.
        var before = provider.Head;
        var commits = provider.Commits.Count;
        using var writes = master.CreateWriteBatch();
        if (batch)
        {
            writes.Insert(PieceSchema.Of(2, 4));
            writes.Insert(PieceSchema.Of(3, 5));
        }

        var attempt = batch ? writes.CommitAsync() : pieces.InsertAsync(PieceSchema.Of(2, 4));
        var refusal = await Assert.ThrowsAsync<LatticeException>(() => attempt.AsTask().WaitAsync(Bound));
        Assert.NotEqual(LatticeErrorEnum.IndeterminateOutcome, refusal.Error);
        var id = Assert.IsType<LatticeOperationId>(refusal.OperationId);
        Assert.Equal(LatticeOperationStateEnum.Pending, provider.Receipts[id].State);
        Assert.Equal(commits, provider.Commits.Count);
        Assert.Equal(before.Sequence, provider.Head.Sequence);
        Assert.Equal(before.LastRootId, provider.Head.LastRootId);
        Assert.Equal(before.Sequence, (ulong)provider.Journal.Count);
        Assert.Equal(before.Sequence, parts.Clock.Sequence);
        Assert.False(table.TryFind(Key(2), out _, out _));
        Assert.False(table.TryFind(Key(3), out _, out _));

        EntityKey Key(long id) => EntityKey.OfInteger(table.Keys.Field.Declaration.Type, id);
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task Independent_writes_share_a_commit_while_a_batch_and_a_no_op_each_take_one_position()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var first = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        await held.ReachedAsync(first);
        var second = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
        using var batch = master.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(3, 5));
        batch.Insert(PieceSchema.Of(4, 6));
        var third = batch.CommitAsync().AsTask();
        var fourth = pieces.DeleteAsync(5L).AsTask();
        var dependent = pieces.ReplaceAsync(PieceSchema.Of(4, 7)).AsTask();
        Assert.Empty(provider.Journal);
        held.Release();

        var results = await Task.WhenAll(first, second, third, fourth, dependent).WaitAsync(Bound);
        Assert.Equal([true, true, true, false, true], results.Select(result => result.Changed));
        Assert.Equal([1UL, 2UL, 3UL, 4UL, 5UL], results.Select(result => result.Position.Sequence));
        Assert.Equal(results.Select(result => result.OperationId), provider.Journal.Select(entry => entry.OperationId));
        Assert.Contains(provider.Commits, group => group.SequenceEqual(results[1..4].Select(result => result.OperationId)));
        Assert.Equal(4L, provider.Head.LastRootId);
        Assert.Equal(7, pieces.Get(4L)!.Name.Length);
        Assert.Equal(results[^1].Position, master.Position);
        foreach (var result in results)
        {
            Assert.Equal(result, (await master.GetOperationStatusAsync(result.OperationId)).Result);
        }
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task A_duplicate_rolls_back_the_admission_group_and_only_the_fresh_id_is_readmitted()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, time, ids.Add);
        var pieces = master.Set("Piece");
        var template = await pieces.DeleteAsync(1L);
        var previous = provider.Receipts[template.OperationId].Admission;
        time.Advance(TimeSpan.FromSeconds(1));
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var first = pieces.DeleteAsync(2L).AsTask();
        await held.ReachedAsync(first);
        var duplicate = pieces.DeleteAsync(1L).AsTask();
        var fresh = pieces.DeleteAsync(3L).AsTask();
        var existingId = ids[2];
        var freshId = ids[3];

        // Simulate a collision with a pending receipt of the same fingerprint.
        // Its promise predates the rolled-back candidate.
        var existing = previous with { OperationId = existingId };
        provider.Receipts.Add(existingId, new(existing, LatticeOperationStateEnum.Pending, null, default));
        var state = provider.Head.AdmissionState.ToArray();
        provider.LookingUp = _ =>
        {
            Assert.Equal(state, provider.Head.AdmissionState.ToArray());
            Assert.False(provider.Receipts.ContainsKey(freshId));
            return Task.CompletedTask;
        };
        held.Release();

        await Task.WhenAll(first, duplicate, fresh).WaitAsync(Bound);
        Assert.Contains(provider.Admissions, group => group.SequenceEqual([existingId, freshId]));
        Assert.Contains(provider.Admissions, group => group.SequenceEqual([freshId]));
        Assert.Contains(existingId, provider.Lookups);
        Assert.Contains(freshId, provider.Lookups);
        Assert.Equal(existing, provider.Receipts[existingId].Admission);
        Assert.Equal(time.GetUtcNow(), provider.Receipts[freshId].Admission.AdmittedAt);
        Assert.Equal(4, provider.Journal.Count);
        Assert.Equal(4, provider.Journal.Select(entry => entry.OperationId).Distinct().Count());
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_survives_close_and_a_dispatcher_that_refuses_notification(bool enqueue)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        using var firstCommit = new HeldEngineCallback();
        using var secondCommit = new HeldEngineCallback();
        provider.Committing = _ => firstCommit.HoldAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var first = pieces.InsertAsync(PieceSchema.Of(1, 1)).AsTask();
        await firstCommit.ReachedAsync(first);
        var sibling = pieces.InsertAsync(PieceSchema.Of(2, 2));
        var caller = pieces.InsertAsync(PieceSchema.Of(3, 3));
        provider.Committing = _ => secondCommit.HoldAsync();
        firstCommit.Release();
        await secondCommit.ReachedAsync();
        await first.WaitAsync(Bound);
        Assert.Equal(2, provider.Commits.Last().Length);
        var context = new RefusingContext(enqueue);
        var callbacks = 0;
        context.Run(() => caller.GetAwaiter().OnCompleted(() => Interlocked.Increment(ref callbacks)));
        var closing = master.CloseAsync().AsTask();
        Assert.False(closing.IsCompleted);
        Assert.False(provider.Released);
        secondCommit.Release();
        await closing.WaitAsync(Bound);
        Assert.True(provider.Released);
        Assert.True(sibling.IsCompleted);
        Assert.True(caller.IsCompleted);
        Assert.Equal(1, context.Posts);
        Assert.Equal(0, callbacks);
        context.Drain();
        Assert.Equal(enqueue ? 1 : 0, callbacks);
        var result = await caller;
        Assert.Equal(2UL, (await sibling).Position.Sequence);
        Assert.Equal(3UL, result.Position.Sequence);

        await using var next = await OpenAsync(provider);
        Assert.Equal(result.Position, next.Position);
        Assert.Equal(result, (await next.GetOperationStatusAsync(result.OperationId)).Result);
        Assert.Equal(3, next.Set("Piece").Enumerate().Count());
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_known_commit_with_failed_publication_faults_the_master_and_replays_every_unpublished_write(bool during)
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add);
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var first = pieces.InsertAsync(PieceSchema.Of(1, 1)).AsTask();
        await held.ReachedAsync(first);
        var second = pieces.InsertAsync(PieceSchema.Of(2, 2)).AsTask();
        var third = pieces.InsertAsync(PieceSchema.Of(3, 3)).AsTask();
        master.ArmFault(during ? EngineFaultPointEnum.DuringPublication : EngineFaultPointEnum.BeforePublication, 1);
        held.Release();
        await first.WaitAsync(Bound);
        await FailureAsync(second, LatticeErrorEnum.IndeterminateOutcome, ids[1]);
        await FailureAsync(third, LatticeErrorEnum.IndeterminateOutcome, ids[2]);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => pieces.Get(2L)).Error);
        Assert.Equal(3, provider.Journal.Count);
        await master.CloseAsync();

        await using var next = await OpenAsync(provider);
        Assert.Equal(3UL, next.Position.Sequence);
        foreach (var id in ids)
        {
            Assert.Equal(LatticeOperationStateEnum.Committed, (await next.GetOperationStatusAsync(id)).State);
        }

        Assert.Equal(3, next.Set("Piece").Enumerate().Count());
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task Rejection_in_a_group_takes_neither_a_position_nor_a_root_id()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        using var held = new HeldEngineCallback();
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));
        provider.Committing = _ => held.HoldAsync();
        var blocker = pieces.DeleteAsync(99L).AsTask();
        await held.ReachedAsync(blocker);
        var before = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
        var duplicate = pieces.InsertAsync(PieceSchema.Of(1, 5)).AsTask();
        var after = pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask();
        held.Release();

        await blocker.WaitAsync(Bound);
        var first = await before.WaitAsync(Bound);
        var rejected = await Assert.ThrowsAsync<LatticeException>(() => duplicate.WaitAsync(Bound));
        var last = await after.WaitAsync(Bound);
        Assert.Equal(LatticeErrorEnum.DuplicateKey, rejected.Error);
        var refused = Assert.IsType<LatticeOperationId>(rejected.OperationId);
        Assert.Equal(3UL, first.Position.Sequence);
        Assert.Equal(4UL, last.Position.Sequence);
        Assert.Equal(3L, provider.Head.LastRootId);
        Assert.Equal(4UL, provider.Head.Sequence);
        Assert.Null(provider.Receipts[refused].Sequence);
        Assert.Equal(4, pieces.Get(1L)!.Name.Length);
        Assert.DoesNotContain(provider.Journal, entry => entry.OperationId == refused);
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task A_lost_group_response_reports_each_id_once_and_does_not_dispatch_queued_work()
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add);
        using var first = new HeldEngineCallback();
        using var second = new HeldEngineCallback();
        var pieces = master.Set("Piece");
        provider.Committing = _ => first.HoldAsync();
        var blocker = pieces.DeleteAsync(1L).AsTask();
        await first.ReachedAsync(blocker);
        var left = pieces.DeleteAsync(2L).AsTask();
        var right = pieces.DeleteAsync(3L).AsTask();
        provider.Committing = _ => second.HoldAsync();
        first.Release();
        await blocker.WaitAsync(Bound);
        await second.ReachedAsync(left);
        var later = pieces.DeleteAsync(4L).AsTask();
        provider.Committed = () => throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "Lost commit reply.");
        second.Release();

        var a = await FailureAsync(left, LatticeErrorEnum.IndeterminateOutcome, ids[1]);
        var b = await FailureAsync(right, LatticeErrorEnum.IndeterminateOutcome, ids[2]);
        Assert.NotSame(a, b);
        await FailureAsync(later, LatticeErrorEnum.Unavailable, ids[3]);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        Assert.Equal(ids.Take(3), provider.Journal.Select(entry => entry.OperationId));
        Assert.Equal(2, provider.Commits.Count);
    }
}
