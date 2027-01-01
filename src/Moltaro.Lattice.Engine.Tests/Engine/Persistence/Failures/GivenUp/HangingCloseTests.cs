using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A close whose provider does not return from the close of the session ends all the same: one attempt after OpenTimeout at the
// most, or for a master that has ended by itself, counted from its end.
public sealed class HangingCloseTests
{
    public static TheoryData<bool, BlockedThreadEnum> Cases => new MatrixTheoryData<bool, BlockedThreadEnum>([false, true], Enum.GetValues<BlockedThreadEnum>());

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_close_ends_although_its_provider_does_not_return_from_the_close_of_the_session(bool faulted, BlockedThreadEnum blocks)
    {
        await using var stalled = await OpenAsync();
        var release = stalled.HoldClose(blocks);
        if (faulted)
        {
            await stalled.LoseLeadershipAsync(id: 1);
            await release.BegunAsync();
        }

        var closing = OwnThread.Run(() => stalled.Master.CloseAsync().AsTask());
        await release.BegunAsync();

        // The thread that says that the time is over, which a provider may block.
        _ = OwnThread.Run(() => stalled.Move(OpenTimeout));
        await PassAsync(stalled.Clock, Attempt, () => closing.IsCompleted,
            passed => $"The close waits {passed} attempts after its time for {release.Name}. The clock: {stalled.Clock.Describe()}.", most: 1);
        await stalled.ExpectNotReleasedAsync(closing, release);

        stalled.ReturnStore();
        await using var next = await DurableMaster.OpenAsync(stalled.Provider, stalled.Clock);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, next.State);
    }
}
