using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// A write that was told IndeterminateOutcome has had its answer: what becomes of its group reaches its caller only through
// a repeat or a status of its ID.
public sealed class OneAnswerTests
{
    private readonly StoreWithStandby _store = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_write_a_child_forwarded_gets_one_reply_also_when_its_group_is_settled_later(bool reaches)
    {
        await using var master = await _store.OpenAsync(MarkedRoot.Schema, listens: true);
        await master.Set("Marked").InsertAsync(MarkedRoot.RecordOf(master.Set("Marked").EntityType, "code")).AsTask().WaitAsync(Bound);
        using var peer = await LoadedPeer.ConnectAsync(master);
        var before = LoadedPeer.RevisionOfCode(master);

        _store.LoseStandby(reaches);
        await peer.SendRequestAsync(1, peer.UpsertOfCode());
        var told = await _store.DriveToResultAsync(peer.ReceiveReplyAsync(1));
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, told.Refusal?.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(before, LoadedPeer.RevisionOfCode(master));

        // The second write of the entity runs after the first is settled, so its reply comes after any other one.
        _store.ReturnStandby();
        await peer.SendRequestAsync(2, peer.UpsertOfCode());
        var frames = await _store.DriveToResultAsync(
            peer.Peer.ReceiveUntilAsync(frame => frame.Kind == ForwardPayload.WriteReply && frame.CorrelationId == 2 && frame.EndsABody));
        Assert.DoesNotContain(frames, frame => frame.Kind == ForwardPayload.WriteReply && frame.CorrelationId == 1);
        Assert.Equal(reaches ? 3UL : 2UL, master.Position.Sequence);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_status_of_a_told_write_is_unknown_at_once_until_the_standby_is_back_on_the_master_and_on_a_child(bool reaches)
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master);
        var pieces = master.Set<PieceSchema.Piece>();
        _store.LoseStandby(reaches);
        var told = pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var id = _store.LastId;
        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, id);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        // No clock moves here.
        foreach (var node in new[] { master, child })
        {
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await node.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
        }

        _store.ReturnStandby();
        await _store.DriveToResultAsync(pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        foreach (var node in new[] { master, child })
        {
            var status = await node.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
            Assert.Equal(reaches ? LatticeOperationStateEnum.Committed : LatticeOperationStateEnum.Unknown, status.State);
            Assert.Equal(reaches ? 1UL : null, status.Result?.Position.Sequence);
        }
    }

    [Fact]
    public async Task A_told_write_whose_caller_cancels_it_afterwards_is_settled_as_any_other()
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        using var caller = new CancellationTokenSource();
        _store.LoseStandby();
        var told = pieces.InsertAsync(PieceSchema.Of(1, 4), caller.Token).AsTask();
        var id = _store.LastId;
        await _store.DriveToFailureAsync(told, LatticeErrorEnum.IndeterminateOutcome, id);

        await caller.CancelAsync();
        await _store.PassWindowsAsync(master, windows: 1);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        _store.ReturnStandby();
        Assert.Equal(2UL, (await _store.DriveToResultAsync(pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask())).Position.Sequence);
        Assert.Equal(4, pieces.Get(1L)?.Name.Length);
        Assert.Equal(1, _store.Sends(id));
    }
}
