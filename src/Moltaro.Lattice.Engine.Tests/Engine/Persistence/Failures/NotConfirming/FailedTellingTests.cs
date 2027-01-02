using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// The callers of a group of three writes, one made on the master and then one of each of its two children, are to be told
// that the outcome is unknown, and a step of that fails. The store holds the group, so each caller still has one answer,
// which never says that the write did not run, and no write holds up the close. The caller on the master holds a lock, whose
// release waits for the writes of an unknown outcome, and not for ever.
public sealed class FailedTellingTests
{
    private readonly FailingStep _refusal;
    private readonly FailingStep _record = new("The queue of the replies could not grow.");
    private readonly FailingStep _answer = new("The answer could not be stored.");
    private readonly StoreWithStandby _store;

    // The call of the write made on the master, which is over at once when the master completes it.
    private ValueTask<LatticeWriteResult> _own;
    private bool _toldBeforeTheFailure;

    public FailedTellingTests()
    {
        _refusal = new FailingStep("The refusal could not be built.", failed: () => _toldBeforeTheFailure = _own.IsCompleted);
        _store = new StoreWithStandby { BeforeToldRefusal = _refusal.Reach, BeforeReplyRecord = _record.Reach, BeforeToldAnswer = _answer.Reach };
    }

    [Fact]
    public async Task Every_caller_of_a_group_has_one_answer_and_the_master_faults_when_the_second_refusal_cannot_be_built()
    {
        _refusal.FailAt(2);

        var (state, replies) = await ExpectOneAnswerEachAsync(_refusal);

        Assert.False(_toldBeforeTheFailure, "The first caller was told before every refusal was built.");
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, state);
        Assert.Equal([1, 1], replies);
    }

    // The child of the second write loses its connection, which tells its caller, and the group goes on.
    [Fact]
    public async Task Every_caller_of_a_group_has_one_answer_and_the_master_stays_Ready_when_the_reply_to_the_second_cannot_be_recorded()
    {
        _record.FailAt(1);

        var (state, replies) = await ExpectOneAnswerEachAsync(_record);

        Assert.Equal(LatticeDatabaseStateEnum.Ready, state);
        Assert.Equal([0, 1], replies);
    }

    // The call on the master has no memory for its answer, and stays without one.
    [Fact]
    public async Task Every_caller_behind_the_first_has_one_answer_and_the_master_stays_Ready_when_the_first_on_the_master_cannot_be_told()
    {
        _answer.FailAt(1);

        var (state, replies) = await ExpectOneAnswerEachAsync(_answer, tellsTheFirst: false);

        Assert.Equal(LatticeDatabaseStateEnum.Ready, state);
        Assert.Equal([1, 1], replies);
    }

    // Returns the state of the master once every caller has its answer, before the close, and how many replies went to each child.
    private async Task<(LatticeDatabaseStateEnum State, int[] Replies)> ExpectOneAnswerEachAsync(FailingStep failing, bool tellsTheFirst = true)
    {
        var master = await _store.OpenAsync(listens: true);
        try
        {
            await using var firstLink = FrameRelay.Start(master.ListenUri!);
            await using var secondLink = FrameRelay.Start(master.ListenUri!);
            await using var first = await _store.OpenChildAsync(master, firstLink.Address);
            await using var second = await _store.OpenChildAsync(master, secondLink.Address);
            var handle = await master.Locks.AcquireExclusiveAsync(LockWire.Team).AsTask().WaitAsync(Bound);
            using var held = new HeldEngineCallback();
            _store.LoseStandbyAfterTheNextCommit(held);
            var before = Returning.InsertAsync(master, 100);
            await held.ReachedAsync(before);

            // The store is asked about the writes of a child first, so that of the master stands before them in the group.
            _own = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
            var ids = new List<LatticeOperationId> { _store.LastId };
            await JoinedAsync(master, writes: 1);
            var forwarded = new List<Task>();
            foreach (var child in new[] { first, second })
            {
                forwarded.Add(Returning.InsertAsync(child, ids.Count + 1));
                ids.Add(_store.LastId);
                await JoinedAsync(master, ids.Count);
            }

            held.Release();
            await before.WaitAsync(Bound);
            await _store.DriveAsync(() => (_own.IsCompleted || !tellsTheFirst) && forwarded.TrueForAll(write => write.IsCompleted),
                "A caller of the group has no answer.");

            Assert.True(failing.HasFailed);
            Assert.Equal(ids, _store.Provider.Commits[^1]);
            if (tellsTheFirst)
            {
                await FailureAsync(_own.AsTask(), LatticeErrorEnum.IndeterminateOutcome, ids[0]);
            }

            await FailureAsync(forwarded[0], LatticeErrorEnum.IndeterminateOutcome, ids[1]);
            await FailureAsync(forwarded[1], LatticeErrorEnum.IndeterminateOutcome, ids[2]);

            var releasing = handle.DisposeAsync().AsTask();
            var state = master.State;
            if (state == LatticeDatabaseStateEnum.Faulted)
            {
                // The fault has ended the locks. On a Ready master the release waits for the group, which only the close ends here.
                Assert.Null(await Eventually.EndsAsync(releasing, "the release of the lock on the faulted master"));
            }

            Assert.Null(await Eventually.EndsAsync(master.CloseAsync().AsTask(), "the close of the master"));
            Assert.Null(await Eventually.EndsAsync(releasing, "the release of the lock"));
            await firstLink.ChildEndedAsync();
            await secondLink.ChildEndedAsync();
            return (state, [RepliesOver(firstLink), RepliesOver(secondLink)]);
        }
        finally
        {
            // Not waited for: after a failure above it may never end.
            _ = master.CloseAsync().AsTask();
        }
    }

    // The master has the writes of the group so far, behind the one before the group.
    private static Task JoinedAsync(EngineDatabase master, int writes) =>
        Eventually.HoldsAsync(() => master.Counters.QueuedWrites == writes + 1, "A write of the group did not reach the master.");

    private static int RepliesOver(FrameRelay link) => link.FromMaster.Count(frame => frame.Kind == FrameKindEnum.WriteReply);
}
