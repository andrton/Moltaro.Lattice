using System.Threading.Channels;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission;

public sealed class DurableWaiterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dependent_can_withdraw_after_its_predecessor_is_excluded_while_an_unrelated_commit_waits(bool batch)
    {
        var provider = new ControlledProvider();
        await using var master = EngineDatabase.Create(provider.Options(PieceSchema.Schema),
            new EngineTestInputs { InitialLastNumber = long.MaxValue, DisableBackgroundMaintenance = true });
        await master.OpenAsync();
        provider.Head = provider.Head with { LastRootId = long.MaxValue };
        var pieces = master.Set<PieceSchema.Piece>();
        using var first = new HeldEngineCallback();
        using var independent = new HeldEngineCallback();
        using var caller = new CancellationTokenSource();
        provider.Committing = _ => first.HoldAsync();
        var blocker = pieces.DeleteAsync(9L).AsTask();
        await first.ReachedAsync(blocker);

        // The insert can prepare, but cannot reserve the number of its lifetime.
        // Both forms of dependent wait until that reservation fails.
        var insert = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        using var writes = master.CreateWriteBatch();
        if (batch)
        {
            writes.Delete("Piece", 1L);
        }

        var dependent = batch ? writes.CommitAsync(caller.Token).AsTask() : pieces.DeleteAsync(1L, caller.Token).AsTask();
        var other = pieces.DeleteAsync(2L).AsTask();
        provider.Committing = _ => independent.HoldAsync();
        first.Release();
        await blocker.WaitAsync(Bound);
        await independent.ReachedAsync(other);
        Assert.False(dependent.IsCompleted);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dependent.WaitAsync(Bound));
        Assert.False(independent.HasContinued);
        independent.Release();

        var failure = await Assert.ThrowsAsync<LatticeException>(() => insert.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        var result = await other.WaitAsync(Bound);
        Assert.Equal(result.OperationId, Assert.Single(provider.Commits.Last()));
        Assert.Null(pieces.Get(1L));
        Assert.Equal(2, provider.Journal.Count);
    }

    [Fact]
    public async Task A_matching_retry_after_the_retention_joins_a_commit_already_dispatched_and_a_different_request_is_expired()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var retention = Tick;
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, time, value => id = value, retention);
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var pieces = master.Set("Piece");
        var original = pieces.DeleteAsync(1L).AsTask();
        await held.ReachedAsync(original);
        time.Advance(retention);
        var matching = pieces.DeleteAsync(1L, id).AsTask();
        var different = pieces.DeleteAsync(2L, id).AsTask();
        time.AdjustUtc(-retention);
        Assert.False(original.IsCompleted);
        held.Release();

        var result = await original.WaitAsync(Bound);
        Assert.Equal(id, result.OperationId);
        Assert.Equal(result, await matching.WaitAsync(Bound));
        await FailureAsync(different, LatticeErrorEnum.OperationExpired, id);
        Assert.Single(provider.Journal);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        await using var next = await OpenAsync(provider, time, retention: retention);
        Assert.Equal(LatticeOperationStateEnum.Expired, (await next.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
    }

    [Fact]
    public async Task A_retry_waiting_for_its_lookup_and_a_fresh_write_behind_it_stay_unknown_and_the_retry_executes_once()
    {
        var provider = new ControlledProvider();
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, capture: value => id = value);
        var pieces = master.Set("Piece");
        var unused = new LatticeOperationId(master.Position.History, master.Parts!.Coordinator.Generation, Guid.NewGuid());
        using var lookup = new HeldEngineCallback();
        provider.LookingUp = _ => lookup.HoldAsync();
        var retry = pieces.DeleteAsync(1L, unused).AsTask();
        await lookup.ReachedAsync(retry);
        var fresh = pieces.DeleteAsync(2L).AsTask();

        Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(unused)).State);
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(id)).State);
        Assert.Equal(unused, Assert.Single(provider.Lookups));
        Assert.False(lookup.HasContinued);
        lookup.Release();

        var results = await Task.WhenAll(retry, fresh).WaitAsync(Bound);
        Assert.Equal(unused, results[0].OperationId);
        Assert.Equal(id, results[1].OperationId);
        provider.LookingUp = null;
        Assert.Equal(results[0], (await master.GetOperationStatusAsync(unused)).Result);
        Assert.Equal(results[0], await pieces.DeleteAsync(1L, unused));
        Assert.Single(provider.Journal, entry => entry.OperationId == unused);
        Assert.Equal(2, provider.Journal.Count);
    }

    [Fact]
    public async Task A_retry_waiting_for_its_lookup_is_answered_before_the_next_group_while_fresh_writes_keep_arriving()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, new ControlledTime());
        var pieces = master.Set<PieceSchema.Piece>();
        var original = await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        var turns = new List<string>();
        var groups = Channel.CreateUnbounded<TaskCompletionSource>();
        provider.LookingUp = _ =>
        {
            Record("lookup");
            return Task.CompletedTask;
        };
        provider.Committing = _ =>
        {
            var group = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Record("group");
            groups.Writer.TryWrite(group);
            return group.Task;
        };

        var key = 100L;
        var writes = new List<Task> { pieces.InsertAsync(PieceSchema.Of(key++, 1)).AsTask() };
        var held = await groups.Reader.ReadAsync().AsTask().WaitAsync(Bound);
        writes.Add(pieces.InsertAsync(PieceSchema.Of(key++, 1)).AsTask());
        var retry = pieces.InsertAsync(PieceSchema.Of(1, 4), original.OperationId).AsTask();
        Record("retry");

        // Every group that reaches the provider has a fresh write prepared behind it.
        for (var group = 0; group < 4; group++)
        {
            writes.Add(pieces.InsertAsync(PieceSchema.Of(key++, 1)).AsTask());
            held.SetResult();
            held = await groups.Reader.ReadAsync().AsTask().WaitAsync(Bound);
        }

        provider.Committing = null;
        held.SetResult();
        Assert.Equal(original, await retry.WaitAsync(Bound));
        await Task.WhenAll(writes).WaitAsync(Bound);

        string[] order;
        lock (turns)
        {
            order = [.. turns];
        }

        var submitted = Array.IndexOf(order, "retry");
        var lookedUp = Array.IndexOf(order, "lookup");
        Assert.True(lookedUp > submitted, string.Join(", ", order));
        Assert.DoesNotContain("group", order[submitted..lookedUp]);
        Assert.Equal(4, order[lookedUp..].Count(turn => turn == "group"));

        void Record(string turn)
        {
            lock (turns)
            {
                turns.Add(turn);
            }
        }
    }
}
