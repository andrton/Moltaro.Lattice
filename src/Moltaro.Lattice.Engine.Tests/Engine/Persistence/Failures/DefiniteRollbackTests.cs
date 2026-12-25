using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// A commit that storage rolled back with certainty, while the master still leads its store: the group
// publishes nothing, gives back everything it held and stores no receipt, and the master stays Ready
// (ILatticePersistenceSession, the three kinds of failure). An unknown outcome and a lost store end otherwise.
public sealed class DefiniteRollbackTests
{
    [Fact]
    public async Task A_definite_rollback_publishes_nothing_gives_back_what_the_group_held_stores_no_receipt_and_leaves_the_master_ready()
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));
        master.DrainRetired();
        var before = master.Counters;

        provider.Committing = _ => Task.FromException(new LatticeException(LatticeErrorEnum.Unavailable, "Rolled back."));
        using (var batch = master.CreateWriteBatch())
        {
            batch.Insert(PieceSchema.Of(2, 5));
            batch.Replace(PieceSchema.Of(1, 6));
            await FailureAsync(batch.CommitAsync().AsTask(), LatticeErrorEnum.Unavailable, ids[1]);
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(1UL, master.Position.Sequence);
        Assert.Null(pieces.Get(2L));
        Assert.Equal(4, pieces.Get(1L)!.Name.Length);
        Assert.False(provider.Receipts.ContainsKey(ids[1]));
        Assert.Single(provider.Journal);
        Assert.Equal(0, master.GetLocalStatus().QueuedWrites);
        master.DrainRetired();
        var after = master.Counters;
        Assert.Equal(before.Arena.PreparedBytes, after.Arena.PreparedBytes);
        Assert.Equal(before.Arena.LiveBytes, after.Arena.LiveBytes);
        Assert.Equal(before.RootEntries, after.RootEntries);
        Assert.Equal(before.PublishedSequence, after.PublishedSequence);

        // The keys the group claimed are free, and its ID was never admitted, so the same request runs.
        provider.Committing = null;
        var independent = await pieces.InsertAsync(PieceSchema.Of(3, 3));
        Assert.Equal(2UL, independent.Position.Sequence);
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await master.GetOperationStatusAsync(ids[1])).State);
        using (var again = master.CreateWriteBatch())
        {
            again.Insert(PieceSchema.Of(2, 5));
            again.Replace(PieceSchema.Of(1, 6));
            var retried = await again.CommitAsync(ids[1]);
            Assert.Equal(ids[1], retried.OperationId);
            Assert.Equal(3UL, retried.Position.Sequence);
        }

        Assert.Equal(6, pieces.Get(1L)!.Name.Length);
        Assert.Equal(3, provider.Journal.Count);
    }

    [Theory]
    [InlineData("rollback")]
    [InlineData("unknown")]
    [InlineData("leadership")]
    public async Task A_definite_rollback_keeps_the_master_while_an_unknown_outcome_or_a_lost_leadership_on_a_taken_store_faults_it(
        string kind)
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));

        // Another master has taken the store, so the leadership cannot be taken back.
        provider.Confirming = _ => Task.FromResult(false);
        switch (kind)
        {
            case "rollback":
                provider.Committing = _ => Task.FromException(new LatticeException(LatticeErrorEnum.Unavailable, "Rolled back."));
                break;
            case "unknown":
                provider.Committed = () => throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "Lost reply.");
                break;
            default:
                provider.Committing = _ => Task.FromException(new LatticeException(LatticeErrorEnum.LeadershipLost, "Session ended."));
                break;
        }

        var write = pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask();
        var expected = kind == "unknown" ? LatticeErrorEnum.IndeterminateOutcome : LatticeErrorEnum.Unavailable;
        await FailureAsync(write, expected, ids[1]);
        Assert.Equal(kind == "rollback" ? LatticeDatabaseStateEnum.Ready : LatticeDatabaseStateEnum.Faulted, master.State);
        Assert.Equal(kind == "unknown", provider.Receipts.ContainsKey(ids[1]));
        Assert.Equal(kind == "rollback" ? 0 : 1, provider.Confirmations);
    }

    // The provider reports what the store decided of the group, and its next call that the leadership is lost.
    [Fact]
    public async Task A_group_of_several_writes_refused_as_its_connection_ended_is_sent_once_and_the_next_write_takes_the_leadership_back()
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add, interval: TimeSpan.FromDays(1));
        var pieces = master.Set<PieceSchema.Piece>();
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var first = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        await held.ReachedAsync(first);
        var refused = false;
        provider.Committing = _ => Task.FromException(refused
            ? new LatticeException(LatticeErrorEnum.LeadershipLost, "The connection ended.")
            : new LatticeException(LatticeErrorEnum.Unavailable, "Rolled back."));
        provider.Confirming = _ =>
        {
            provider.Committing = null;
            return Task.FromResult(true);
        };
        var group = new[] { 2, 3, 4 }.Select(id => pieces.InsertAsync(PieceSchema.Of(id, 4)).AsTask()).ToArray();
        await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == 4, "The writes do not wait behind the held commit.");
        held.Release();
        await first;

        for (var index = 0; index < group.Length; index++)
        {
            await FailureAsync(group[index], LatticeErrorEnum.Unavailable, ids[index + 1]);
        }

        refused = true;
        LatticeOperationId[][] sent = [[ids[0]], [ids[1], ids[2], ids[3]]];
        Assert.Equal(sent, provider.Commits);
        Assert.Equal(0, provider.Confirmations);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        Assert.Equal(2UL, (await pieces.InsertAsync(PieceSchema.Of(2, 4))).Position.Sequence);
        Assert.Equal(1, provider.Confirmations);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [Fact]
    public async Task A_group_refused_for_lost_leadership_is_sent_again_once_the_leadership_is_back()
    {
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add);
        provider.Committing = _ =>
        {
            provider.Committing = null;
            return Task.FromException(new LatticeException(LatticeErrorEnum.LeadershipLost, "Session ended."));
        };

        var result = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));
        Assert.Equal(ids[0], result.OperationId);
        Assert.Equal(1UL, result.Position.Sequence);
        Assert.Equal(1, provider.Confirmations);
        Assert.Equal(2, provider.Commits.Count);
        Assert.Single(provider.Journal);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }
}
