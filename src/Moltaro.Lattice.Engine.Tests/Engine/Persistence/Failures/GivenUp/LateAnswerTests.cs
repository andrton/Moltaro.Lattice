using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// The result of a call given up counts for nothing, a success as little as a failure: it publishes nothing, gives no caller
// a second outcome and changes nothing of the master. What the store holds then is what a reopen shows, by the ID.
public sealed class LateAnswerTests
{
    // Settled: the store has the commit, which only answers late. Otherwise a success means that the store finishes it late,
    // after the end of its master, as PostgreSQL can.
    public static TheoryData<AfterwardsEnum, LateAnswerEnum> Cases()
    {
        var cases = new TheoryData<AfterwardsEnum, LateAnswerEnum>();
        foreach (var afterwards in Enum.GetValues<AfterwardsEnum>())
        {
            foreach (var answer in Enum.GetValues<LateAnswerEnum>())
            {
                cases.Add(afterwards, answer);
            }
        }

        return cases;
    }

    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [MemberData(nameof(Cases))]
    public async Task The_late_answer_of_a_commit_publishes_nothing_and_a_reopen_tells_the_truth(AfterwardsEnum afterwards, LateAnswerEnum answer)
    {
        await using var stalled = await OpenAsync();
        var clock = stalled.Master.Parts!.Clock;
        var call = stalled.Stuck("a commit");
        Hold(stalled, call, answer, arrived: afterwards == AfterwardsEnum.Settled);
        var write = stalled.Insert(1);
        await call.BegunAsync();
        await stalled.BringAboutAsync(afterwards);

        // The one outcome of the caller, before the call returns.
        var published = afterwards is AfterwardsEnum.Settled or AfterwardsEnum.SentAgain;
        if (published)
        {
            Assert.Equal(1UL, (await stalled.ResultAsync(write)).Position.Sequence);
        }
        else
        {
            await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[0]);
        }

        var state = stalled.Master.State;
        call.Return();
        await stalled.ReturnedAsync();
        Assert.Equal(published ? 1UL : 0UL, clock.Sequence);
        Assert.Equal(state, stalled.Master.State);
        if (published)
        {
            await stalled.GoesOnAsync(2, position: 2);
        }

        await stalled.CloseAsync();
        await stalled.ExpectAfterReopenAsync(stalled.Ids[0], key: 1, committed: published || answer == LateAnswerEnum.Success);

        // Read again once an engine that took the answer for one of its own would have gone on with it.
        Assert.Equal(published ? 2UL : 0UL, clock.Sequence);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, stalled.Master.State);
    }

    // The admission state of the commit is older than the one that was committed since.
    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_late_success_of_a_commit_does_not_set_the_generation_of_new_operation_ids_back(bool ofARotation)
    {
        await using var stalled = await OpenAsync();
        var first = (await stalled.Insert(1).WaitAsync(Bound)).OperationId.Generation;
        var call = stalled.Stuck("a commit whose answer does not come");
        stalled.Provider.Answering = cancellationToken =>
        {
            stalled.Provider.Answering = null;
            return call.HoldAsync(cancellationToken);
        };
        if (ofARotation)
        {
            stalled.Move(WriteCoordinator.GenerationDuration);
            await call.BegunAsync();
            stalled.Move(Attempt);
            await stalled.WaitsAsync();
        }
        else
        {
            var write = stalled.Insert(2);
            await stalled.GiveUpAsync(call);
            await stalled.ResultAsync(write);
        }

        stalled.Move(WriteCoordinator.GenerationDuration);
        var latest = (await stalled.Insert(3).WaitAsync(Bound)).OperationId.Generation;
        Assert.Equal(first + (ofARotation ? 2 : 1), latest);
        await stalled.WaitsAsync();

        call.Return();
        await stalled.ReturnedAsync();
        var next = await stalled.Insert(4).WaitAsync(Bound);
        Assert.Equal(latest, next.OperationId.Generation);
        Assert.Equal(LatticeOperationStateEnum.Committed,
            (await stalled.Master.GetOperationStatusAsync(next.OperationId).AsTask().WaitAsync(Bound)).State);
        stalled.ExpectOneCallAtATime();
    }

    // A late "lost" of a question given up would end a master that has its store.
    [Theory(Skip = StalledCalls.NotGivenUpYet)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_late_answer_of_a_question_whether_the_master_leads_changes_nothing(bool leads)
    {
        await using var stalled = await OpenAsync();
        var question = stalled.HoldNextQuestion(leads: leads);
        stalled.LoseNextAnswer();
        var write = stalled.Insert(1);
        await question.BegunAsync();
        var arms = stalled.Clock.ArmCount;
        stalled.Move(Attempt);
        await stalled.PassOneMoreAttemptAsync();
        await stalled.DriveAsync(arms, () => write.IsCompleted, "The group was not settled.");
        Assert.Equal(1UL, (await write).Position.Sequence);

        question.Return();
        await stalled.ReturnedAsync();
        await stalled.GoesOnAsync(2, position: 2);
    }

    // The receipts of a lookup given up belong to nobody any more.
    [Fact(Skip = StalledCalls.NotGivenUpYet)]
    public async Task The_late_answer_of_a_lookup_gives_the_caller_no_second_outcome()
    {
        await using var stalled = await OpenAsync();
        var original = await stalled.Insert(1).WaitAsync(Bound);
        var lookup = stalled.Stuck("the lookup of the repeat");
        stalled.Provider.LookingUp = cancellationToken =>
        {
            stalled.Provider.LookingUp = null;
            return lookup.HoldAsync(cancellationToken);
        };
        var repeat = stalled.Pieces.InsertAsync(PieceSchema.Of(1, 4), original.OperationId).AsTask();
        await lookup.BegunAsync();
        stalled.Move(Attempt);
        await stalled.PassOneMoreAttemptAsync();
        await FailureAsync(repeat, LatticeErrorEnum.Unavailable, original.OperationId);

        lookup.Return();
        await stalled.ReturnedAsync();
        Assert.Equal(original, (await stalled.Master.GetOperationStatusAsync(original.OperationId).AsTask().WaitAsync(Bound)).Result);
        await stalled.GoesOnAsync(2, position: 2);
    }

    // The next commit waits in the call and then ends as given.
    private static void Hold(StalledMaster stalled, StuckCall call, LateAnswerEnum answer, bool arrived)
    {
        if (arrived)
        {
            stalled.Provider.Answering = HoldAsync;
        }
        else
        {
            stalled.Provider.Committing = HoldAsync;
        }

        async Task HoldAsync(CancellationToken cancellationToken)
        {
            (stalled.Provider.Committing, stalled.Provider.Answering) = (null, null);
            await call.HoldAsync(cancellationToken);
            if (Failure(answer) is { } failure)
            {
                throw failure;
            }
        }
    }

    private static Exception? Failure(LateAnswerEnum answer) => answer switch
    {
        LateAnswerEnum.Success => null,
        LateAnswerEnum.RolledBack => new LatticeException(LatticeErrorEnum.Unavailable, "The store rolled the commit back."),
        LateAnswerEnum.Unknown => new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The store did not say how the commit ended."),
        LateAnswerEnum.LeadershipLost => new LatticeException(LatticeErrorEnum.LeadershipLost, "The connection had ended before the commit was sent."),
        LateAnswerEnum.ConnectionLost => new IOException("The connection ended."),
        _ => new OperationCanceledException("The commit was cancelled."),
    };
}
