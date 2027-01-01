using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;

// A save or a move that was given up can reach the store long after. The store takes it or refuses it, and either way no change
// is lost, none comes back, the base does not go back, and the engine hears nothing of it.
public sealed class LateBaseCallTests
{
    public static TheoryData<BaseCallKindEnum, LateReturnEnum> Late()
    {
        var late = new TheoryData<BaseCallKindEnum, LateReturnEnum>();
        foreach (var when in Enum.GetValues<LateReturnEnum>())
        {
            late.Add(BaseCallKindEnum.Save, when);
            late.Add(BaseCallKindEnum.Move, when);
        }

        return late;
    }

    // The call was made for a piece that is deleted since.
    [Theory]
    [MemberData(nameof(Late))]
    public async Task A_save_or_a_move_that_reaches_the_store_after_it_was_given_up_loses_no_change_and_brings_none_back(
        BaseCallKindEnum kind, LateReturnEnum late)
    {
        var provider = new ControlledProvider { TakesLateBaseCalls = true };
        await using var stalled = await OpenAsync(provider: provider, checkpointBytes: 1);
        var call = stalled.HoldNextBaseCall(kind);
        await stalled.ResultAsync(stalled.Insert(1));
        await stalled.FailCheckpointAsync(call, failures: 1);
        await stalled.ResultAsync(stalled.Pieces.DeleteAsync(1L).AsTask());
        await stalled.ResultAsync(stalled.Insert(2));

        switch (late)
        {
            case LateReturnEnum.BeforeTheNextCheckpoint:
                await ReturnAsync(call);
                Assert.Equal(1, kind == BaseCallKindEnum.Save ? provider.Saves.Count : provider.Moves.Count);

                // As the store would be found after a crash here.
                await ExpectSecondPieceOnlyAsync(provider.Copy());
                Assert.Equal(0UL, stalled.Master.CheckpointPosition);
                await SaveNextAsync(stalled);
                break;

            case LateReturnEnum.AfterTheNextCheckpoint:
                await SaveNextAsync(stalled);
                await ReturnAsync(call);
                await stalled.GoesOnAsync(id: 3, position: 4);
                await stalled.ResultAsync(stalled.Pieces.DeleteAsync(3L).AsTask());
                break;

            case LateReturnEnum.AfterTheClose:
                await stalled.CloseAsync();
                await ReturnAsync(call);
                break;

            default:
                await stalled.CloseAsync();
                await using (await DurableMaster.OpenAsync(provider, stalled.Clock))
                {
                    await ReturnAsync(call);
                }

                break;
        }

        Assert.Equal(0, provider.BaseCallsOut);
        await stalled.CloseAsync();
        Assert.Equal(provider.Head.Sequence, provider.Head.BaseSequence);
        Assert.Single(provider.Base);
        await ExpectSecondPieceOnlyAsync(provider);
    }

    // The base then holds later images than its position says, and the journal behind that position is there. Our store refuses
    // such a move; the engine does not rely on it.
    [Fact]
    public async Task A_move_given_up_that_takes_effect_between_the_saves_and_the_move_of_the_next_checkpoint_loses_nothing_when_the_master_dies_then()
    {
        var provider = new ControlledProvider { TakesLateBaseCalls = true, TakesLateMovesBehindASave = true };
        await using var stalled = await OpenAsync(provider: provider, checkpointBytes: 1);
        var move = stalled.HoldNextBaseCall(BaseCallKindEnum.Move);
        await stalled.ResultAsync(stalled.Insert(1));
        await stalled.FailCheckpointAsync(move, failures: 1);
        await stalled.ResultAsync(stalled.Pieces.DeleteAsync(1L).AsTask());
        await stalled.ResultAsync(stalled.Insert(2));

        // As the store would be found after the death of the master.
        ControlledProvider? found = null;
        provider.Moving = async _ =>
        {
            provider.Moving = null;
            await ReturnAsync(move);
            found = provider.Copy();
        };
        await SaveNextAsync(stalled);

        Assert.Equal([1UL, 3UL], provider.Moves);
        Assert.NotNull(found);
        Assert.Equal(1UL, found.Head.BaseSequence);
        await ExpectSecondPieceOnlyAsync(found);
        Assert.Equal((1UL, 3UL), found.JournalRead);

        await stalled.CloseAsync();
        await ExpectSecondPieceOnlyAsync(provider);
    }

    private static async Task SaveNextAsync(StalledMaster stalled)
    {
        await stalled.PassCheckpointPauseAsync(failures: 1);
        await stalled.CheckpointFailuresAsync(0, "once the next checkpoint was due");
        Assert.Equal(3UL, stalled.Provider.Head.BaseSequence);
        Assert.Equal(3UL, stalled.Master.CheckpointPosition);
    }

    private static async Task ExpectSecondPieceOnlyAsync(ControlledProvider store)
    {
        await using var reopened = await DurableMaster.OpenAsync(store);
        Assert.Equal([2L], reopened.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id));
    }
}
