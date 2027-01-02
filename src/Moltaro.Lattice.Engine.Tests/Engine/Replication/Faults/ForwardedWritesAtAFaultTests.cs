using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// What a child hears of the writes it has forwarded when its Durable master faults: one true outcome for each, wherever
// the fault meets it (docs/guide/writes-and-outcomes.md).
public sealed class ForwardedWritesAtAFaultTests
{
    private static readonly TimeSpan AdmissionTimeout = new LatticeDatabaseOptions().OperationAdmissionTimeout;

    [Fact]
    public async Task At_a_fault_a_child_hears_of_its_confirmed_write_that_it_ran_of_the_sent_one_that_it_may_have_and_of_every_other_that_it_did_not()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);

        // The turn of the store under a write of the master, the answer to the sent write, the sender of the master and that
        // of the child.
        using var turn = new HeldEngineCallback();
        using var answer = new HeldEngineCallback();
        using var replies = new HeldEngineCallback();
        using var frames = new HeldEngineCallback();
        var holdsReplies = false;
        var holdsFrames = false;
        var framesOfRequests = 0;
        var afterFirstSend = HeldChildLink.HoldAfterFirstSend(frames);
        var ids = new List<LatticeOperationId>();

        var store = faulting.Store;
        var master = await faulting.OpenAsync(new EngineTestInputs
        {
            Time = TimeProvider.System,
            OperationTime = faulting.Operations,
            LeadershipTime = faulting.Leadership,
            ChildSilenceTime = new StillTime(),
            BeforeMasterReplyDrain = _ => Volatile.Read(ref holdsReplies) ? new ValueTask(replies.HoldAsync()) : default,
            ObserveMasterRequestFrame = _ => Interlocked.Increment(ref framesOfRequests),
            DisableBackgroundMaintenance = true,
        });
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address, submitting: ids.Add), new EngineTestInputs
        {
            Time = TimeProvider.System,
            SilenceTime = new StillTime(),
            BeforeChildSendAdmission = bytes =>
            {
                if (Volatile.Read(ref holdsFrames))
                {
                    afterFirstSend(bytes);
                }
            },
        });

        Volatile.Write(ref holdsReplies, true);
        var (confirmed, confirmedId) = Submit(101);
        await Eventually.HoldsAsync(() => store.Journal.Count == 1 && master.Counters.QueuedWrites == 0, "The store did not confirm the first write.");

        // Two writes wait for the turn, and the group that takes it has no room for the second beside the first.
        store.Committing = _ => turn.HoldAsync();
        var own = Returning.InsertAsync(master, 1_000);
        await turn.ReachedAsync(own);
        store.Committing = null;
        var (sent, sentId) = Submit(102);
        await AdmittedAsync(master, 2);
        var (prepared, preparedId) = Submit(103, data: (int)CommitGroup.MaxEncodedSize);
        await AdmittedAsync(master, 3);
        store.Answering = async _ =>
        {
            if (store.Commits[^1].Contains(sentId))
            {
                await answer.HoldAsync();
                throw FaultingMaster.LostAnswer();
            }
        };
        turn.Release();
        await answer.ReachedAsync(sent);
        Assert.Contains(preparedId, store.Lookups);
        Assert.DoesNotContain(store.Commits, group => group.Contains(preparedId));

        // What the master admits from now on waits for the next lookup, until no slot is left.
        var repeat = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(101, 8), confirmedId).AsTask();
        var (looked, lookedId) = Submit(104);
        await AdmittedAsync(master, 4);
        var local = Enumerable.Range(1_001, CommitGroup.MaxOperations - 4).Select(key => Returning.InsertAsync(master, key)).ToList();
        await AdmittedAsync(master, CommitGroup.MaxOperations);
        var (waiting, waitingId) = Submit(105);
        await Eventually.HoldsAsync(() => faulting.Operations.HasTimerDueIn(AdmissionTimeout), "The write does not wait for a slot of its master.");
        var taken = Volatile.Read(ref framesOfRequests);
        Volatile.Write(ref holdsFrames, true);
        var (incoming, incomingId) = Submit(106, data: 1024 * 1024);
        await frames.ReachedAsync(incoming);
        await Eventually.HoldsAsync(() => Volatile.Read(ref framesOfRequests) > taken, "No frame of the last request reached the master.");
        Assert.Equal([sentId], store.Commits[^1]);

        store.Confirming = _ => Task.FromResult(false);
        answer.Release();
        await faulting.FaultedAsync();
        replies.Release();
        await Eventually.HoldsAsync(() => link.FromMaster.Any(frame => frame.Kind == FrameKindEnum.Closed), "The Faulted master did not tell its child that it has ended.");
        frames.Release();

        Assert.Equal(confirmedId, (await confirmed.WaitAsync(Bound)).OperationId);
        await DurableMaster.FailureAsync(sent, LatticeErrorEnum.IndeterminateOutcome, sentId);
        await ExpectNotExecutedAsync(prepared, preparedId);
        await ExpectNotExecutedAsync(looked, lookedId);
        await ExpectNotExecutedAsync(repeat, confirmedId);
        await ExpectNotExecutedAsync(waiting, waitingId);
        await ExpectNotExecutedAsync(incoming, incomingId);
        foreach (var write in local)
        {
            ExpectNotExecuted(await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(Bound)));
        }

        Assert.Equal([confirmedId, (await own).OperationId, sentId], store.Journal.Select(entry => entry.OperationId));
        Assert.Equal(3, store.Receipts.Count);
        await Returning.AwayAsync(child, LatticeStatusReasonEnum.MasterClosed);
        Assert.Equal([101, 1_000], Returning.KeysOf(child));
        Assert.Equal(FrameKindEnum.Closed, link.FromMaster[^1].Kind);
        Assert.Single(link.FromMaster, frame => frame.Kind == FrameKindEnum.Closed);

        (Task<LatticeWriteResult> Write, LatticeOperationId Id) Submit(long key, int? data = null)
        {
            var write = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(key, 8, data: data)).AsTask();
            return (write, ids[^1]);
        }
    }

    // Another master has the store, which therefore refused the write for good: this call did not run, and an earlier one may
    // have under its ID. The same text stands when the store had rolled the write back and the master went on.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task At_a_fault_a_child_hears_of_the_write_that_a_taken_store_refused_that_this_call_did_not_run(bool repeat)
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        var ids = new List<LatticeOperationId>();
        var store = faulting.Store;
        var master = await faulting.OpenAsync();
        await using var child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(master.ListenUri!, submitting: ids.Add),
            new EngineTestInputs { Time = TimeProvider.System });
        LatticeOperationId repeatOf = default;
        if (repeat)
        {
            store.Committing = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "The store rolled the write back.");
            var earlier = Returning.InsertAsync(child, 1);
            repeatOf = Assert.Single(ids);
            await ExpectNotExecutedAsync(earlier, repeatOf);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        }

        store.Confirming = _ => Task.FromResult(false);
        store.Committing = _ => throw new LatticeException(LatticeErrorEnum.LeadershipLost, "Another master has the store.");
        var write = repeat
            ? child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8), repeatOf).AsTask()
            : Returning.InsertAsync(child, 1);

        await ExpectNotExecutedAsync(write, Assert.Single(ids));
        await faulting.FaultedAsync();
        await Returning.AwayAsync(child, LatticeStatusReasonEnum.MasterClosed);
        Assert.Empty(store.Journal);
    }

    private static Task AdmittedAsync(EngineDatabase master, int writes) =>
        Eventually.HoldsAsync(() => master.Counters.QueuedWrites == writes, () => $"The master has admitted {master.Counters.QueuedWrites} writes, not {writes}.");

    private static async Task ExpectNotExecutedAsync(Task write, LatticeOperationId id) =>
        ExpectNotExecuted(await DurableMaster.FailureAsync(write, LatticeErrorEnum.Unavailable, id));

    // One text for the master and the child, which do not know whether an earlier call had the ID.
    private static void ExpectNotExecuted(LatticeException failure)
    {
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Contains("This call was not executed", failure.Message, StringComparison.Ordinal);
        Assert.Contains("an earlier call may have run under its ID", failure.Message, StringComparison.Ordinal);
    }
}
