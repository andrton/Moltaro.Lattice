using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;

// Each save given up keeps its thread, its connection and some megabytes until the driver returns, which can take as long as
// the network stays silent. So two are out at most (docs/design/checkpoint-and-load.md, "Checkpoint").
public sealed class TwoSavesOutTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task While_two_saves_are_out_no_third_begins_each_due_checkpoint_counts_as_failed_and_the_next_one_saves_once_one_has_returned(
        int returning)
    {
        const int Failed = 6;
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var first = stalled.HoldNextBaseCall(BaseCallKindEnum.Save);
        await stalled.ResultAsync(stalled.Insert(1));
        await stalled.FailCheckpointAsync(first, failures: 1);
        var second = stalled.HoldNextBaseCall(BaseCallKindEnum.Save);
        await stalled.PassCheckpointPauseAsync(failures: 1);
        await stalled.FailCheckpointAsync(second, failures: 2);

        for (var failures = 2; failures < Failed; failures++)
        {
            await stalled.PassCheckpointPauseAsync(failures);
            await stalled.CheckpointFailuresAsync(failures + 1, "while two saves were out");
        }

        Assert.Empty(stalled.Provider.Saves);
        Assert.Equal(2, stalled.Provider.BaseCallsOut);
        await stalled.GoesOnAsync(id: 2, position: 2);

        StuckCall[] saves = [first, second];
        await ReturnAsync(saves[returning]);
        Assert.Equal(1, stalled.Provider.BaseCallsOut);
        await stalled.PassCheckpointPauseAsync(Failed);
        await stalled.CheckpointFailuresAsync(0, "once a save had returned");
        Assert.Equal(2UL, stalled.Provider.Head.BaseSequence);
        Assert.Equal(2, stalled.Provider.Base.Count);

        await ReturnAsync(saves[1 - returning]);
        Assert.Equal(0, stalled.Provider.BaseCallsOut);
        await stalled.GoesOnAsync(id: 3, position: 3);
    }
}
