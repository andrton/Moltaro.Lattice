using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// The callers of a group of three writes, one made on the master and then two of its child, are to be told that the outcome
// is unknown, and a step of that fails. The store holds the group, so each caller still has one answer, which never says that
// the write did not run, and no write holds up the close.
public sealed class FailedTellingTests
{
    private readonly FailingStep _refusal = new("The refusal could not be built.");
    private readonly FailingStep _record = new("The queue of the replies could not grow.");
    private readonly FailingStep _locks = new("The locks of the caller could not take in what they wait for.");
    private readonly StoreWithStandby _store;

    public FailedTellingTests() => _store = new StoreWithStandby
    {
        BeforeToldRefusal = _refusal.Reach,
        BeforeReplyRecord = _record.Reach,
        BeforeToldLocks = _locks.Reach,
    };

    [Fact]
    public async Task Every_caller_of_a_group_has_one_answer_and_the_master_faults_when_the_second_refusal_cannot_be_built()
    {
        _refusal.FailAt(2);

        Assert.Equal(LatticeDatabaseStateEnum.Faulted, await ExpectOneAnswerEachAsync(_refusal));
    }

    // The first reply of the connection is that of the second write of the group.
    [Fact]
    public async Task Every_caller_of_a_group_has_one_answer_when_the_reply_to_the_second_cannot_be_recorded()
    {
        _record.FailAt(1);

        await ExpectOneAnswerEachAsync(_record);
    }

    [Fact]
    public async Task Every_caller_of_a_group_has_one_answer_when_the_locks_of_the_one_on_the_master_cannot_take_in_what_they_wait_for()
    {
        _locks.FailAt(1);

        await ExpectOneAnswerEachAsync(_locks);
    }

    // Returns the state of the master once every caller has its answer, before the close.
    private async Task<LatticeDatabaseStateEnum> ExpectOneAnswerEachAsync(FailingStep failing)
    {
        var master = await _store.OpenAsync(listens: true);
        try
        {
            await using var link = FrameRelay.Start(master.ListenUri!);
            await using var child = await _store.OpenChildAsync(master, link.Address);
            using var held = new HeldEngineCallback();
            _store.LoseStandbyAfterTheNextCommit(held);
            var before = Returning.InsertAsync(master, 100);
            await held.ReachedAsync(before);

            // The store is asked about the writes of a child first, so that of the master stands before them in the group.
            var writes = new List<Task>();
            var ids = new List<LatticeOperationId>();
            foreach (var node in new[] { master, child, child })
            {
                writes.Add(Returning.InsertAsync(node, writes.Count + 1));
                ids.Add(_store.LastId);
                await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == writes.Count + 1, "A write of the group did not reach the master.");
            }

            held.Release();
            await before.WaitAsync(Bound);
            await _store.DriveAsync(() => writes.TrueForAll(write => write.IsCompleted), "A caller of the group has no answer.");

            Assert.True(failing.HasFailed);
            Assert.Equal(ids, _store.Provider.Commits[^1]);
            for (var place = 0; place < writes.Count; place++)
            {
                await FailureAsync(writes[place], LatticeErrorEnum.IndeterminateOutcome, ids[place]);
            }

            var state = master.State;
            Assert.Null(await Eventually.EndsAsync(master.CloseAsync().AsTask(), "the close of the master"));
            await link.ChildEndedAsync();
            var answered = link.FromMaster.Where(frame => frame.Kind == FrameKindEnum.WriteReply).Select(frame => frame.CorrelationId).ToList();
            Assert.Equal(answered.Distinct(), answered);
            return state;
        }
        finally
        {
            // Not waited for: after a failure above it may never end.
            _ = master.CloseAsync().AsTask();
        }
    }
}
