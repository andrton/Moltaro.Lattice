using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;

// Each call of a checkpoint that was given up keeps its thread and its connection, and a save some megabytes, until the driver
// returns, which can take as long as the network stays silent. So two are out at most (docs/design/checkpoint-and-load.md,
// "Checkpoint").
public sealed class TwoSavesOutTests
{
    // The checkpoint whose move is out has saved before.
    [Theory]
    [InlineData(BaseCallKindEnum.Save, 0)]
    [InlineData(BaseCallKindEnum.Save, 1)]
    [InlineData(BaseCallKindEnum.Move, 0)]
    [InlineData(BaseCallKindEnum.Move, 1)]
    public async Task While_a_save_and_another_call_are_out_no_third_begins_each_due_checkpoint_counts_as_failed_and_the_next_one_saves_once_one_has_returned(
        BaseCallKindEnum other, int returning)
    {
        const int Failed = 6;
        await using var stalled = await OpenAsync(checkpointBytes: 1);
        var first = stalled.HoldNextBaseCall(BaseCallKindEnum.Save);
        await stalled.ResultAsync(stalled.Insert(1));
        await stalled.FailCheckpointAsync(first, failures: 1);
        var second = stalled.HoldNextBaseCall(other);
        await stalled.PassCheckpointPauseAsync(failures: 1);
        await stalled.FailCheckpointAsync(second, failures: 2);

        for (var failures = 2; failures < Failed; failures++)
        {
            await stalled.PassCheckpointPauseAsync(failures);
            await stalled.CheckpointFailuresAsync(failures + 1, "while two calls were out");
        }

        Assert.Equal(other == BaseCallKindEnum.Save ? 0 : 1, stalled.Provider.Saves.Count);
        Assert.Equal(2, stalled.Provider.BaseCallsOut);
        await stalled.GoesOnAsync(id: 2, position: 2);

        StuckCall[] calls = [first, second];
        await ReturnAsync(calls[returning]);
        Assert.Equal(1, stalled.Provider.BaseCallsOut);
        await stalled.PassCheckpointPauseAsync(Failed);
        await stalled.CheckpointFailuresAsync(0, "once a call had returned");
        Assert.Equal(2UL, stalled.Provider.Head.BaseSequence);
        Assert.Equal(2, stalled.Provider.Base.Count);

        await ReturnAsync(calls[1 - returning]);
        Assert.Equal(0, stalled.Provider.BaseCallsOut);
        await stalled.GoesOnAsync(id: 3, position: 3);
    }
}
