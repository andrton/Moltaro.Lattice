using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// A reply that a master owes its child is recorded once or not at all. When its record or the wake of the sender after it
// fails, the child has one true reply or loses its connection, which tells it that the outcome is unknown.
public sealed class FailedReplyTests
{
    private readonly FailingStep _record = new("The queue of the replies could not grow.");
    private readonly FailingStep _wake = new("The senders could not be woken.");

    // A Durable master finds the result of the first call in its store, a MemoryOnly one in its memory.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_that_repeats_a_committed_write_has_one_reply_or_none_when_the_wake_after_its_record_fails(bool durable)
    {
        await using var faulting = new FaultingMaster(durable ? FaultKindEnum.ReplacedMaster : FaultKindEnum.FailedPublication);
        await using var link = FrameRelay.Start((await OpenMasterAsync(faulting)).ListenUri!);
        await using var child = await OpenChildAsync(link);
        var first = await Returning.InsertAsync(child, 1).WaitAsync(Bound);
        _wake.FailAt(1);

        var repeat = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8), first.OperationId).AsTask();

        if (await Eventually.EndsAsync(repeat) is { } failure)
        {
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(failure).Error);
        }
        else
        {
            Assert.Equal(first, await repeat);
        }

        await ExpectNoSecondReplyAsync(link, child);
    }

    [Fact]
    public async Task A_child_that_asks_for_the_status_of_a_write_has_one_reply_or_none_when_the_wake_after_its_record_fails()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.FailedPublication);
        await using var link = FrameRelay.Start((await OpenMasterAsync(faulting)).ListenUri!);
        await using var child = await OpenChildAsync(link);
        var first = await Returning.InsertAsync(child, 1).WaitAsync(Bound);
        _wake.FailAt(1);

        var asking = child.GetOperationStatusAsync(first.OperationId).AsTask();

        Assert.Null(await Eventually.EndsAsync(asking));
        Assert.Contains((await asking).State, new[] { LatticeOperationStateEnum.Committed, LatticeOperationStateEnum.Unknown });
        await ExpectNoSecondReplyAsync(link, child);
    }

    [Fact]
    public async Task A_child_whose_write_is_refused_has_one_reply_or_none_when_the_wake_after_its_record_fails()
    {
        await using var faulting = new FaultingMaster(FaultKindEnum.FailedPublication);
        await using var link = FrameRelay.Start((await OpenMasterAsync(faulting)).ListenUri!);
        await using var child = await OpenChildAsync(link);
        await Returning.InsertAsync(child, 1).WaitAsync(Bound);
        _wake.FailAt(1);

        var refused = Assert.IsType<LatticeException>(await Eventually.EndsAsync(Returning.InsertAsync(child, 1)));

        Assert.Contains(refused.Error, new[] { LatticeErrorEnum.DuplicateKey, LatticeErrorEnum.IndeterminateOutcome });
        await ExpectNoSecondReplyAsync(link, child);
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

    private Task<EngineDatabase> OpenMasterAsync(FaultingMaster faulting) => faulting.OpenAsync(new EngineTestInputs
    {
        Time = TimeProvider.System,
        OperationTime = faulting.Operations,
        LeadershipTime = faulting.Leadership,
        BeforeReplyRecord = _record.Reach,
        BeforeReplyWake = _wake.Reach,
        DisableBackgroundMaintenance = true,
    });

    private static Task<EngineDatabase> OpenChildAsync(FrameRelay link) =>
        ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address), new EngineTestInputs());

    // The master sends its replies in the order of their records, so a second one comes before that of a later write and
    // before the end of the connection, one of which ends this write.
    private async Task ExpectNoSecondReplyAsync(FrameRelay link, EngineDatabase child)
    {
        await Eventually.EndsAsync(Returning.InsertAsync(child, 2));
        Assert.True(_wake.HasFailed);
        var answered = link.FromMaster.Where(frame => frame.Kind == FrameKindEnum.WriteReply).Select(frame => frame.CorrelationId).ToList();
        Assert.Equal(answered.Distinct(), answered);
    }
}
