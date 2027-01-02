using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// A reply that a master owes its child is recorded once or not at all. A wake of the sender that fails takes nothing back:
// the sender finds the reply at its next look, which it takes for each sign of life, on a clock that only the test moves. A
// record that fails tells the child that the outcome is unknown.
public sealed class FailedReplyTests
{
    private readonly ControlledTime _silence = new();
    private readonly FailingStep _record = new("The queue of the replies could not grow.");
    private readonly FailingStep _wake = new("The senders could not be woken.");
    private EngineDatabase? _master;
    private bool _failsTheWakeOfTheNextReply;
    private bool _wokeUnderTheLock;

    // The answer comes from the memory of the master.
    [Fact]
    public async Task A_child_that_repeats_a_committed_write_has_the_result_of_the_first_once_when_the_wake_after_its_record_fails()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.FailedPublication);
        var master = await OpenMasterAsync(faulting);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var first = await Returning.InsertAsync(master, 1).WaitAsync(Bound);
        Volatile.Write(ref _failsTheWakeOfTheNextReply, true);

        var repeat = RepeatAsync(child, first.OperationId);

        await EndsAtTheNextLookAsync(repeat);
        Assert.Equal(first, await repeat);
        await ExpectOneReplyEachAsync(master, link, child);
    }

    [Fact]
    public async Task A_child_that_asks_for_the_status_of_a_committed_write_is_told_once_when_the_wake_after_its_record_fails()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.FailedPublication);
        var master = await OpenMasterAsync(faulting);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var first = await Returning.InsertAsync(master, 1).WaitAsync(Bound);
        Volatile.Write(ref _failsTheWakeOfTheNextReply, true);

        var asking = child.GetOperationStatusAsync(first.OperationId).AsTask();

        await EndsAtTheNextLookAsync(asking);
        Assert.Equal(LatticeOperationStateEnum.Committed, (await asking).State);
        await ExpectOneReplyEachAsync(master, link, child);
    }

    [Fact]
    public async Task A_child_whose_write_is_refused_has_the_refusal_once_when_the_wake_after_its_record_fails()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.FailedPublication);
        var master = await OpenMasterAsync(faulting);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        await Returning.InsertAsync(master, 1).WaitAsync(Bound);
        Volatile.Write(ref _failsTheWakeOfTheNextReply, true);

        var refused = Returning.InsertAsync(child, 1);

        await EndsAtTheNextLookAsync(refused);
        Assert.Equal(LatticeErrorEnum.DuplicateKey, Assert.IsType<LatticeException>(await Eventually.EndsAsync(refused)).Error);
        await ExpectOneReplyEachAsync(master, link, child);
    }

    // The hold of the lock of the writes that finds the answer records it, and the senders are woken after that hold. No sign
    // of life is due, so nothing else would bring the reply.
    [Fact]
    public async Task A_child_that_repeats_a_write_found_in_the_store_has_its_reply_once_and_without_a_sign_of_life()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        var master = await OpenMasterAsync(faulting);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var first = await Returning.InsertAsync(master, 1).WaitAsync(Bound);

        var repeat = RepeatAsync(child, first.OperationId);

        Assert.Null(await Eventually.EndsAsync(repeat));
        Assert.Equal(first, await repeat);
        await ExpectOneReplyEachAsync(master, link, child);
        Assert.False(Volatile.Read(ref _wokeUnderTheLock), "The senders were woken under the lock of the writes.");
    }

    // The publication wakes the senders before it gives the outcomes of its writes.
    [Fact]
    public async Task A_write_of_the_master_has_its_outcome_and_reaches_the_child_when_the_wake_after_its_publication_fails()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.ReplacedMaster);
        var master = await OpenMasterAsync(faulting);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        _wake.FailAt(1);

        var write = Returning.InsertAsync(master, 1);

        Assert.Null(await Eventually.EndsAsync(write));
        Assert.True(_wake.HasFailed);
        var position = (await write).Position;
        await LookAgainUntilAsync(() => Returning.FollowsAt(child, position), "The child did not follow the write.");
        ConnectionProbe.ExpectOneStands(master);
    }

    // The child loses its connection, and the master keeps nothing of it: no one sends a reply that was not recorded, so no
    // one would give back later what it was charged.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reply_that_could_not_be_recorded_leaves_no_charge_in_the_budget_of_the_master(bool asksForAStatus)
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.FailedPublication);
        var master = await OpenMasterAsync(faulting);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var first = await Returning.InsertAsync(child, 1).WaitAsync(Bound);
        _record.FailAt(1);

        Task asking = asksForAStatus ? child.GetOperationStatusAsync(first.OperationId).AsTask() : Returning.InsertAsync(child, 1);

        await Eventually.EndsAsync(asking);
        Assert.True(_record.HasFailed);
        await ConnectionProbe.NoneAsync(master);
        await HeldInventory.ComesToRestAsync(master);
    }

    // The unknown outcome is recorded in the place of the result, with the one charge of both.
    [Fact]
    public async Task A_repeat_whose_result_could_not_be_recorded_has_an_unknown_outcome_over_its_connection_and_leaves_no_charge()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.FailedPublication);
        var master = await OpenMasterAsync(faulting);
        await using var link = FrameRelay.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var first = await Returning.InsertAsync(master, 1).WaitAsync(Bound);
        _record.FailAt(1);

        var repeat = RepeatAsync(child, first.OperationId);

        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(await Eventually.EndsAsync(repeat)).Error);
        Assert.True(_record.HasFailed);
        await ExpectOneReplyEachAsync(master, link, child);
        await HeldInventory.ComesToRestAsync(master);
    }

    private async Task<EngineDatabase> OpenMasterAsync(FaultingMaster faulting)
    {
        _master = await faulting.OpenAsync(new EngineTestInputs
        {
            Time = TimeProvider.System,
            OperationTime = faulting.Operations,
            LeadershipTime = faulting.Leadership,
            SilenceTime = _silence,
            ChildSilenceTime = new StillTime(),
            BeforeReplyRecord = Recording,
            BeforeSendersWake = Waking,
            DisableBackgroundMaintenance = true,
        });
        return _master;
    }

    // It never takes its master for dead, whose signs of life come only as the test moves their clock.
    private static Task<EngineDatabase> OpenChildAsync(FrameRelay link) => ReplicationNodes.OpenChildAsync(
        Returning.ChildOptions(link.Address), new EngineTestInputs { Time = TimeProvider.System, SilenceTime = new StillTime() });

    private static Task<LatticeWriteResult> RepeatAsync(EngineDatabase child, LatticeOperationId id) =>
        child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8), id).AsTask();

    // The thread that records a reply wakes the senders for it next, and nothing else of the test wakes them meanwhile.
    private void Recording()
    {
        _record.Reach();
        if (Interlocked.Exchange(ref _failsTheWakeOfTheNextReply, false))
        {
            _wake.FailAt(1);
        }
    }

    private void Waking()
    {
        if (_master?.Parts?.Writes.IsHeldByCurrentThread == true)
        {
            Volatile.Write(ref _wokeUnderTheLock, true);
        }

        _wake.Reach();
    }

    private async Task EndsAtTheNextLookAsync(Task asking)
    {
        await LookAgainUntilAsync(() => asking.IsCompleted, "The child has no reply although the master gave its signs of life.");
        Assert.True(_wake.HasFailed);
    }

    // Moves the clock of the signs of life once the wake has failed, each time the sender waits for the next one.
    private Task LookAgainUntilAsync(Func<bool> condition, string failure) => Eventually.HoldsAsync(() =>
    {
        if (_wake.HasFailed && _silence.HasTimerDueIn(MasterSilence.DefaultInterval))
        {
            _silence.Advance(MasterSilence.DefaultInterval);
            _silence.DeliverDueTimers();
        }

        return condition();
    }, failure);

    // The master sends its replies in the order of their records, so a second one comes before that of a later write.
    private static async Task ExpectOneReplyEachAsync(EngineDatabase master, FrameRelay link, EngineDatabase child)
    {
        Assert.Null(await Eventually.EndsAsync(Returning.InsertAsync(child, 2)));
        ConnectionProbe.ExpectOneStands(master);
        var answered = link.FromMaster.Where(frame => frame.Kind == FrameKindEnum.WriteReply).Select(frame => frame.CorrelationId).ToList();
        Assert.Equal([1UL, 2UL], answered);
    }
}
