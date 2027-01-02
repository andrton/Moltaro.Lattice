using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// A master that says it has ended says with it that every write without a reply did not run. So a Faulted master says it
// to a child only once the reply of every write of that child that it has decided is recorded
// (docs/design/milestone-1-engine-contract.md, "Why Closed is true when it is sent").
public sealed class RepliesBeforeTheEndTests
{
    // The store has refused the write, and its turn is free: a check of the leadership on another thread faults the master.
    [Fact]
    public async Task A_child_hears_the_refusal_of_its_write_before_the_end_of_a_master_that_another_thread_faulted()
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.ReplacedMaster);
        await Returning.InsertAsync(nodes.Child, 1);
        var writing = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 1));

        await nodes.Faulting.FaultAsync(id: 2);

        await nodes.ExpectNotToldOfTheEndAsync(writing);
        nodes.LetTheReplyGo();
        await ErrorAsync(writing, LatticeErrorEnum.DuplicateKey);
        await nodes.ExpectToldOfTheEndLastAsync();
    }

    // The thread that faults the master has the outcome to tell: the store holds the write and its answer was lost, or the
    // publication failed on the thread that received the write.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_hears_that_the_outcome_of_its_write_is_unknown_before_the_end_of_the_master_that_faulted_with_it(bool durable)
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(durable ? FaultKindEnum.ReplacedMaster : FaultKindEnum.FailedPublication);
        await Returning.InsertAsync(nodes.Child, 1);
        nodes.Faulting.FaultWithTheNextWrite();
        var writing = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 2));

        await nodes.Faulting.FaultedAsync();

        await nodes.ExpectNotToldOfTheEndAsync(writing);
        nodes.LetTheReplyGo();
        await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        await nodes.ExpectToldOfTheEndLastAsync();
        Assert.Equal(durable ? 2 : 0, nodes.Faulting.Store.Journal.Count);
    }

    // The master is Closed by the time the fault ends its connections, and no longer only Faulted. The store holds the write,
    // whose answer was lost.
    [Fact]
    public async Task A_child_hears_that_the_outcome_of_its_write_is_unknown_before_the_end_of_a_Faulted_master_that_closes_meanwhile()
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.ReplacedMaster);
        using var fault = new HeldEngineCallback();
        nodes.BeforeFaultNotification = fault.Hold;
        await Returning.InsertAsync(nodes.Child, 1);
        nodes.Faulting.FaultWithTheNextWrite();
        var holding = nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 2));
        await fault.ReachedAsync(holding);
        await nodes.Faulting.FaultedAsync();

        var closing = nodes.Master.CloseAsync().AsTask();
        fault.Release();
        var writing = await holding;

        await nodes.ExpectNotToldOfTheEndAsync(writing);
        nodes.LetTheReplyGo();
        await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        await nodes.ExpectToldOfTheEndLastAsync();
        Assert.Null(await Eventually.EndsAsync(closing));
        Assert.Equal(2, nodes.Faulting.Store.Journal.Count);
    }

    // The release of a lock waits for the writes before it, so the connection counts those apart from the later ones. The
    // store has refused the first write, and the fault refuses the second, which waited for the store.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_that_released_a_lock_between_two_writes_hears_the_replies_of_both_before_the_end_of_a_Faulted_master(bool inOrder)
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.ReplacedMaster);
        await Returning.InsertAsync(nodes.Child, 1);
        var held = await nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var first = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 1));
        _ = held.DisposeAsync().AsTask();
        var second = Returning.InsertAsync(nodes.Child, 2);
        await Eventually.HoldsAsync(() => nodes.Master.Counters.QueuedWrites == 1, "The second write does not wait at the master.");

        await nodes.Faulting.FaultAsync(id: 3);
        await nodes.NextReply.ReachedAsync(second);

        // The end of the connection settles which writes it waits for, so it has begun before either reply goes.
        await nodes.ExpectNotToldOfTheEndAsync(first);

        if (inOrder)
        {
            nodes.LetTheReplyGo();
            await ErrorAsync(first, LatticeErrorEnum.DuplicateKey);
            await nodes.ExpectNotToldOfTheEndAsync(second, nodes.NextReply);
            nodes.NextReply.Release();
        }
        else
        {
            nodes.NextReply.Release();
            await ErrorAsync(second, LatticeErrorEnum.Unavailable);
            await nodes.ExpectNotToldOfTheEndAsync(first);
            nodes.LetTheReplyGo();
        }

        await ErrorAsync(first, LatticeErrorEnum.DuplicateKey);
        await ErrorAsync(second, LatticeErrorEnum.Unavailable);
        await nodes.ExpectToldOfTheEndLastAsync(held: 2);
        Assert.Equal(3, nodes.Sent.Count(frame => frame.Kind == FrameKindEnum.WriteReply));
    }

    // The write stands since its first call, so the worst the child could hear of the repeat is that nothing ran.
    [Fact]
    public async Task A_child_that_repeats_a_committed_write_hears_its_result_before_the_end_of_a_master_that_faults_meanwhile()
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.FailedPublication);
        var first = await Returning.InsertAsync(nodes.Child, 1);
        var repeating = await nodes.HoldTheReplyAsync(child =>
            child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8), first.OperationId).AsTask());

        await nodes.Faulting.FaultAsync(id: 2);

        await nodes.ExpectNotToldOfTheEndAsync(repeating);
        nodes.LetTheReplyGo();
        Assert.Equal(first, await repeating.WaitAsync(Bound));
        await nodes.ExpectToldOfTheEndLastAsync();
    }

    // The write is published, and the queue of the replies could not take its success. The master faults with it, and what
    // it records in the place of the success is that the outcome is unknown.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_hears_that_the_outcome_of_its_write_is_unknown_before_the_end_of_the_master_that_could_not_record_its_success(bool durable)
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(durable ? FaultKindEnum.ReplacedMaster : FaultKindEnum.FailedPublication);
        await Returning.InsertAsync(nodes.Child, 1);
        var writing = await nodes.HoldTheReplyAfterAFailedRecordAsync(child => Returning.InsertAsync(child, 2));

        await nodes.Faulting.FaultedAsync();

        await nodes.ExpectNotToldOfTheEndAsync(writing);
        nodes.LetTheReplyGo();
        await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        await nodes.ExpectToldOfTheEndLastAsync();
        Assert.Equal(durable ? 2 : 0, nodes.Faulting.Store.Journal.Count);
    }

    // The same for the result of a write that stands since its first call: the master stays Ready until something else ends it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_that_repeats_a_committed_write_hears_that_the_outcome_is_unknown_before_the_end_of_a_master_that_could_not_record_its_result(bool durable)
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(durable ? FaultKindEnum.ReplacedMaster : FaultKindEnum.FailedPublication);
        var first = await Returning.InsertAsync(nodes.Child, 1);
        var repeating = await nodes.HoldTheReplyAfterAFailedRecordAsync(child =>
            child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8), first.OperationId).AsTask());
        Assert.Equal(LatticeDatabaseStateEnum.Ready, nodes.Master.State);

        await nodes.Faulting.FaultAsync(id: 2);

        await nodes.ExpectNotToldOfTheEndAsync(repeating);
        nodes.LetTheReplyGo();
        await ErrorAsync(repeating, LatticeErrorEnum.IndeterminateOutcome);
        await nodes.ExpectToldOfTheEndLastAsync();
    }

    // Nothing is left that could tell the child of its write, so the master may not say either that it did not run.
    [Fact]
    public async Task A_child_whose_reply_could_not_be_recorded_at_all_loses_a_Faulted_master_by_a_reset()
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.ReplacedMaster);
        await Returning.InsertAsync(nodes.Child, 1);
        var writing = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 1));
        await nodes.Faulting.FaultAsync(id: 2);
        await nodes.ExpectNotToldOfTheEndAsync(writing);

        nodes.LoseTheReply();

        await ExpectLostWithTheReplyAsync(nodes, writing);
    }

    // No end of this master will come to tell the child of its write. The run of the store that could not tell it goes on with
    // the next one, and the write holds up the close no more.
    [Fact]
    public async Task A_child_whose_refusal_a_Ready_master_could_not_record_loses_its_connection_comes_back_by_itself_and_has_its_next_write_stored()
    {
        var record = new FailingStep("The queue of the replies could not grow.");
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        var master = await faulting.OpenAsync(new EngineTestInputs
        {
            Time = TimeProvider.System,
            OperationTime = faulting.Operations,
            LeadershipTime = faulting.Leadership,
            BeforeReplyRecord = record.Reach,
            DisableBackgroundMaintenance = true,
        });
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await Returning.OpenChildAsync(link, Returning.ReturningByItself());
        await Returning.InsertAsync(child, 1);

        record.FailAt(1);
        var refused = Returning.InsertAsync(child, 1);

        var failure = Assert.IsType<LatticeException>(await Eventually.EndsAsync(refused));
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
        await Returning.BackAsync(child, link, pass: 2);
        var next = Returning.InsertAsync(child, 2);
        Assert.Null(await Eventually.EndsAsync(next));
        Assert.Contains((await next).OperationId, faulting.Store.Journal.Select(entry => entry.OperationId));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    // The master reads no further request of its child while it owes a reply that the budget holds nothing for. One whose
    // first record failed is owed until the one in its place is sent, and then no more.
    [Fact]
    public async Task A_reply_without_a_charge_whose_first_record_failed_is_owed_until_the_one_in_its_place_is_sent()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.FailedPublication);
        var master = await faulting.OpenAsync();
        var record = new FailingStep("The queue of the replies could not grow.");
        var replies = new RecordedReplies(master.Parts!.Delivery, master.Budget)
        {
            Reset = static () => Assert.Fail("No connection stands behind these replies."),
            BeforeRecord = record.Reach,
        };
        record.FailAt(1);
        replies.Owe();
        Assert.Throws<OutOfMemoryException>(() => replies.Succeed(1, charge: 0, default));
        Assert.False(replies.WhenAnswered().IsCompleted, "A reply that was not recorded counts as recorded.");

        replies.Refuse(1, charge: 0, NotExecutedFailure.OfFault(), indexId: null);

        Assert.True(replies.WhenAnswered().IsCompleted, "The reply recorded in the place of the first does not count as recorded.");
        Assert.False(replies.WhenSent().IsCompleted, "A reply counts as sent before the sender has taken it.");
        Assert.True(replies.TryTake(out var reply));
        replies.Release(reply);
        Assert.False(replies.OwesUncharged, "A reply is still owed once the only one was sent.");
    }

    // A reply that stays away ends the connection without a word of the end, so the child does not know whether its write ran.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_whose_reply_stays_away_loses_a_Faulted_master_by_a_reset_at_the_time_of_a_slow_peer_or_at_an_uncertain_retirement(bool uncertain)
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.ReplacedMaster);
        await Returning.InsertAsync(nodes.Child, 1);
        var writing = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 1));
        await nodes.Faulting.FaultAsync(id: 2);
        await nodes.ExpectNotToldOfTheEndAsync(writing);
        await nodes.Faulting.StoreReleasedAsync();

        if (uncertain)
        {
            LoseTheRetirement(nodes.Master);
        }
        else
        {
            Advance(nodes.Delivery, ReplicationNodes.BeyondTheBound - Tick);
            nodes.ExpectNotToldOfTheEnd();
            ConnectionProbe.ExpectOneStands(nodes.Master);
            Advance(nodes.Delivery, Tick);
        }

        await ExpectLostWithTheReplyAsync(nodes, writing);
    }

    // The master cannot say which writes ran, so it waits for no reply and for no clock.
    [Fact]
    public async Task A_child_loses_a_master_that_faults_with_an_uncertain_retirement_by_a_reset_at_once()
    {
        await using var nodes = await HeldReplyNodes.OpenAsync(FaultKindEnum.ReplacedMaster);
        await Returning.InsertAsync(nodes.Child, 1);
        var writing = await nodes.HoldTheReplyAsync(child => Returning.InsertAsync(child, 1));

        LoseTheRetirement(nodes.Master);

        await ExpectLostWithTheReplyAsync(nodes, writing);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, nodes.Master.State);
    }

    // The connection ends without the reply, which is still held or was lost.
    private static async Task ExpectLostWithTheReplyAsync(HeldReplyNodes nodes, Task writing)
    {
        await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        nodes.LetTheReplyGo();
        await ConnectionProbe.NoneAsync(nodes.Master);
        nodes.ExpectNotToldOfTheEnd();
        await Returning.AwayAsync(nodes.Child, LatticeStatusReasonEnum.ConnectionLost);
    }

    // What a turn of the maintenance does that cannot tell whether memory it retired is still read.
    private static void LoseTheRetirement(EngineDatabase master)
    {
        var parts = master.Parts!;
        Action notify;
        lock (parts.Writes)
        {
            notify = parts.Coordinator.FaultMaintenance();
        }

        notify();
    }
}
