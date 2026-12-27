using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.DocumentSchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// What an application has read before a reload names the same state after it, or none: a revision, a version and an
// operation ID of a state that the next master does not have are never taken for one it has.
public sealed class RevisionsOverAReloadTests
{
    // Both masters have written the same at the same sequences, so only the history tells their states apart.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_that_names_a_state_read_before_a_reload_is_taken_in_the_same_history_and_refused_in_another(bool anotherHistory)
    {
        string[] keys = ["replaced", "replaced by name", "updated", "left"];
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { Schema = DocumentSchema.Schema });
        var child = nodes.Child;
        await InsertAsync(nodes.Master, keys);
        await Eventually.AtAsync(child, nodes.Master.Position);
        var (left, leftRevision) = Read(child, "left");
        var (byClass, _) = Read(child, "replaced");
        var byName = child.Set("Document").Get("replaced by name")!;
        var (_, updatedRevision) = Read(child, "updated");
        var update = child.Set<Document>().CreateUpdate("updated");
        var isNew = update.SetAdd("Tags", "RED");
        update.MapSet("Counts", "two", 2L);
        update.Assign("Owner", "next");
        (byClass.Owner, byName["Owner"]) = ("next", "next");

        if (anotherHistory)
        {
            var sequence = nodes.Master.Position.Sequence;
            nodes.TakeOver(await nodes.OpenMasterAsync(round: 1), round: 1);
            await InsertAsync(nodes.Master, keys);
            Assert.Equal(sequence, nodes.Master.Position.Sequence);
            nodes.Link.Refusing = false;
        }
        else
        {
            await nodes.LoseTooMuchAsync();
        }

        await nodes.ReloadedAsync();
        foreach (var key in keys)
        {
            ExpectSame(nodes.Master, child, key);
        }

        var (now, nowRevision) = Read(child, "left");
        Assert.Equal(!anotherHistory, nowRevision == leftRevision);
        Assert.Equal(!anotherHistory, now.Version == left.Version);

        Task[] writes =
        [
            child.Set<Document>().ReplaceAsync(byClass).AsTask(),
            child.Set("Document").ReplaceAsync(byName).AsTask(),
            update.CommitAsync(updatedRevision).AsTask(),
        ];
        foreach (var write in writes)
        {
            if (anotherHistory)
            {
                await ErrorAsync(write, LatticeErrorEnum.RevisionConflict);
            }
            else
            {
                await write.WaitAsync(Bound);
            }
        }

        foreach (var key in keys)
        {
            ExpectSame(nodes.Master, child, key);
            Assert.Equal(anotherHistory || key == "left" ? "first" : "next", Read(child, key).Document.Owner);
        }

        if (!anotherHistory)
        {
            Assert.False(isNew.Changed);
            Assert.Equal(2, Read(child, "updated").Document.Counts["two"]);
        }
    }

    // The store failed over to a copy that lacks the last write of the master before, which the child had, and the next
    // master wrote another state of the same entity at the same sequence. The line of the store names as many leaderships. A
    // repeat of the lost write is the first one the next master hears of, so it decides on it as on a new write.
    [Theory]
    [InlineData(2)]
    [InlineData(300)]
    public async Task What_a_child_has_of_a_write_that_a_failover_lost_is_not_taken_for_the_state_the_next_master_wrote_in_its_place(int leaderships)
    {
        const long kept = 1_001, replaced = 1_002;
        using var freed = new HeldEngineCallback();
        var (store, _) = await FailoverNodes.LedByAsync(leaderships - 1);
        await using var first = await FailoverNodes.OpenMasterAsync(store);
        await using var link = ReturningLink.Start(first.ListenUri!);
        await using var child = await OpenChildAsync(link, new EngineTestInputs
        {
            AtReloadStep = step =>
            {
                if (step == ReloadStepEnum.Freed)
                {
                    freed.Hold();
                }
            },
        });
        var pieces = child.Set<PieceSchema.Piece>();
        var there = await InsertAsync(child, kept).WaitAsync(Bound);
        var standby = store.Copy();
        var lost = await InsertAsync(child, replaced).WaitAsync(Bound);
        Assert.True(pieces.TryGet(kept, out _, out var keptRevision));
        Assert.True(pieces.TryGet(replaced, out _, out var lostRevision));
        var (ofKept, ofLost) = (pieces.CreateUpdate(kept), pieces.CreateUpdate(replaced));
        ofKept.Assign("Count", 7);
        ofLost.Assign("Count", 7);

        await using var next = await FailoverNodes.OpenMasterAsync(standby);
        var other = await next.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(replaced, 20)).AsTask().WaitAsync(Bound);
        Assert.Equal((lost.Position.History, lost.Position.Sequence), (other.Position.History, other.Position.Sequence));
        link.LeadTo(next.ListenUri!);
        link.Cut();
        await freed.ReachedAsync();
        Assert.Equal(LatticeOperationStateEnum.Unknown, await StateAsync(there));
        Assert.Equal(LatticeOperationStateEnum.Unknown, await StateAsync(lost));

        freed.Release();
        await ReloadsOf.ExpectAsync(child, link, next.Position);

        Assert.True(pieces.TryGet(replaced, out var now, out var revision));
        Assert.Equal(20, now.Name.Length);
        Assert.NotEqual(lostRevision, revision);
        await ErrorAsync(ofLost.CommitAsync(lostRevision).AsTask(), LatticeErrorEnum.RevisionConflict);
        await ofKept.CommitAsync(keptRevision).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Committed, await StateAsync(there));
        Assert.Equal(LatticeOperationStateEnum.Unknown, await StateAsync(lost));
        Assert.Equal(there, await pieces.InsertAsync(PieceSchema.Of(kept, 8), there.OperationId).AsTask().WaitAsync(Bound));
        await ErrorAsync(pieces.InsertAsync(PieceSchema.Of(replaced, 8), lost.OperationId).AsTask(), LatticeErrorEnum.DuplicateKey);

        async Task<LatticeOperationStateEnum> StateAsync(LatticeWriteResult write) =>
            (await child.GetOperationStatusAsync(write.OperationId).AsTask().WaitAsync(Bound)).State;
    }
}
