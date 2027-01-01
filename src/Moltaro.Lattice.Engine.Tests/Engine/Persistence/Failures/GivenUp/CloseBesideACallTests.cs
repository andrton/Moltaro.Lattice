using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A close beside a call to the store that never returns ends: it waits for a send in progress until its attempt ends, for
// any other call one attempt more at most, and for no call given up. The session is closed while that call is still out.
public sealed class CloseBesideACallTests
{
    public static TheoryData<StoreCallKindEnum> Kinds() => new(Enum.GetValues<StoreCallKindEnum>());

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_close_of_a_Ready_master_beside_a_call_that_never_returns_ends_within_two_attempts(StoreCallKindEnum kind)
    {
        await using var stalled = await OpenAsync(checks: kind == StoreCallKindEnum.Check);
        var (call, told) = await BeginAsync(stalled, kind);

        // The attempt of the call, and then the one more that the engine waits for a call to which nothing is lent.
        var closing = stalled.Master.CloseAsync().AsTask();
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await Eventually.HoldsAsync(() => closing.IsCompleted || stalled.Clock.HasTimerDueIn(Attempt),
                () => $"The close waits for the call without an end after {attempt - 1} attempts.");
            stalled.Move(Attempt);
        }

        await closing.WaitAsync(Bound);
        await ExpectClosedAsync(stalled, call, told);
    }

    // The master has ended by itself: its session is released without waiting for the close, and nothing more has to pass.
    [Theory]
    [InlineData(StoreCallKindEnum.Commit)]
    [InlineData(StoreCallKindEnum.ArrivedCommit)]
    [InlineData(StoreCallKindEnum.Check)]
    public async Task A_close_of_a_Faulted_master_beside_a_call_that_never_returned_ends_at_once(StoreCallKindEnum kind)
    {
        await using var stalled = await OpenAsync(checks: kind == StoreCallKindEnum.Check);
        var (call, told) = await BeginAsync(stalled, kind);
        stalled.TakeStoreAway();
        stalled.Move(Attempt);
        await stalled.WindowBeginsAsync();
        if (kind == StoreCallKindEnum.Check)
        {
            await stalled.PassOneMoreAttemptAsync();
        }

        stalled.Move(Recovery);
        await stalled.FaultsAsync("at the end of its window");
        await Eventually.HoldsAsync(() => stalled.Provider.CloseCalls == 1, "The master that ended did not let its store go.");

        await stalled.CloseAsync();
        await ExpectClosedAsync(stalled, call, told);
    }

    // The two attempts are for all that a close waits for together, its session included (ILatticeDatabase.CloseAsync).
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_close_beside_a_call_that_never_returns_and_whose_session_does_not_close_either_ends_within_OpenTimeout_and_two_attempts(
        StoreCallKindEnum kind)
    {
        await using var stalled = await OpenAsync(checks: kind == StoreCallKindEnum.Check);
        var (call, told) = await BeginAsync(stalled, kind);
        var release = stalled.HoldClose();
        var closing = stalled.Master.CloseAsync().AsTask();
        var passed = await PassAsync(stalled.Clock, Attempt, () => release.HasBegun, Waits);
        stalled.Move(OpenTimeout);
        await PassAsync(stalled.Clock, Attempt, () => closing.IsCompleted, more => Waits(passed + more), most: 2 - passed);
        await stalled.ExpectNotReleasedAsync(closing, release);
        await told();
        await ReturnAsync(call);
        await stalled.ReturnedAsync();

        string Waits(int attempts) =>
            $"After {attempts} attempts the close waits for {(release.HasBegun ? $"{release.Name}, whose time is over" : call.Name)}. The clock: {stalled.Clock.Describe()}.";
    }

    // Two instances of one process have nothing in common: the call that is out belongs to the first one alone.
    [Fact]
    public async Task The_store_can_be_opened_again_in_the_same_process_while_a_call_of_the_closed_master_is_still_out()
    {
        await using var stalled = await OpenAsync();
        var (call, told) = await BeginAsync(stalled, StoreCallKindEnum.Commit);
        var closing = stalled.Master.CloseAsync().AsTask();
        stalled.Move(Attempt);
        await closing.WaitAsync(Bound);
        await told();

        // The second master commits its first state as it opens.
        stalled.Provider.Committing = null;
        await using var reopened = await DurableMaster.OpenAsync(stalled.Provider, stalled.Clock);
        var pieces = reopened.Set<PieceSchema.Piece>();
        Assert.Equal(1UL, (await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(Bound)).Position.Sequence);
        call.Return();
        await stalled.ReturnedAsync();
        Assert.Null(pieces.Get(1L));
        Assert.Equal(2UL, (await pieces.InsertAsync(PieceSchema.Of(3, 4)).AsTask().WaitAsync(Bound)).Position.Sequence);
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await reopened.GetOperationStatusAsync(stalled.Ids[0]).AsTask().WaitAsync(Bound)).State);
    }

    private static async Task ExpectClosedAsync(StalledMaster stalled, StuckCall call, Func<Task> told)
    {
        Assert.Equal(LatticeDatabaseStateEnum.Closed, stalled.Master.State);
        Assert.Equal(1, stalled.Provider.CloseCalls);
        Assert.Equal(1, stalled.Provider.CallsOut);
        stalled.ExpectOneCallAtATime();

        // The caller has its outcome before the call returns, and the return of the call concerns nobody.
        await told();
        call.Return();
        await stalled.ReturnedAsync();
        Assert.Equal(1, stalled.Provider.CloseCalls);
    }

    // Makes a call of the kind that never returns, and gives with it the check of what the one who waits for it is told: an
    // unknown outcome for a write that the store may hold, and a refusal for a write of which nothing was executed.
    private static async Task<(StuckCall Call, Func<Task> Told)> BeginAsync(StalledMaster stalled, StoreCallKindEnum kind)
    {
        var provider = stalled.Provider;
        var call = stalled.Stuck(kind.ToString());
        var told = () => Task.CompletedTask;
        switch (kind)
        {
            case StoreCallKindEnum.Commit:
                provider.Committing = call.HoldAsync;
                told = InDoubt(stalled.Insert(1));
                break;

            case StoreCallKindEnum.ArrivedCommit:
                provider.Answering = call.HoldAsync;
                told = InDoubt(stalled.Insert(1));
                break;

            case StoreCallKindEnum.SettlingLookup:
                stalled.LoseNextAnswer();
                provider.LookingUp = call.HoldAsync;
                told = InDoubt(stalled.Insert(1));
                break;

            case StoreCallKindEnum.RepeatLookup:
                await stalled.Insert(1).WaitAsync(Bound);
                provider.LookingUp = call.HoldAsync;
                var repeat = stalled.Pieces.InsertAsync(PieceSchema.Of(1, 4), stalled.Ids[0]).AsTask();
                told = () => FailureAsync(repeat, LatticeErrorEnum.Unavailable, stalled.Ids[0]);
                break;

            case StoreCallKindEnum.StatusLookup:
                await stalled.Insert(1).WaitAsync(Bound);
                provider.LookingUp = call.HoldAsync;
                var status = stalled.Master.GetOperationStatusAsync(stalled.Ids[0]).AsTask();
                told = async () => Assert.Equal(LatticeOperationStateEnum.Unknown, (await status.WaitAsync(Bound)).State);
                break;

            case StoreCallKindEnum.Check:
                provider.Confirming = ConfirmAsync;
                stalled.Move(Interval);
                break;

            case StoreCallKindEnum.RecoveryQuestion:
                stalled.LoseNextAnswer();
                provider.Confirming = ConfirmAsync;
                told = InDoubt(stalled.Insert(1));
                break;

            case StoreCallKindEnum.Removal:
                await stalled.Insert(1).WaitAsync(Bound);
                stalled.Clock.Advance(new LatticeDatabaseOptions().OperationRetention + (3 * WriteCoordinator.GenerationDuration));
                provider.Removing = (_, cancellationToken) => call.HoldAsync(cancellationToken);
                var retirement = stalled.Master.RetireReceiptsAsync();
                told = () => Eventually.EndsAsync(retirement);
                break;

            default:
                provider.Committing = call.HoldAsync;
                stalled.Move(WriteCoordinator.GenerationDuration);
                break;
        }

        await call.BegunAsync();
        return (call, told);

        Func<Task> InDoubt(Task write) => () => FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, stalled.Ids[0]);

        async Task<bool> ConfirmAsync(CancellationToken cancellationToken)
        {
            await call.HoldAsync(cancellationToken);
            return true;
        }
    }
}
