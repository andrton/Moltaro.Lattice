using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine.Writes;

// The windows in which this master takes its store back after a failure (StoreRecovery), and what is done once they end
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends").
internal sealed partial class DurableStore
{
    // Under the turn: takes the leadership back within the window, and carries out for the master how the window ends
    // (StoreRecovery.AskAsync). True once the session leads. False when the store answers and does not confirm: the master
    // goes on, every write that waits has been refused, and the caller decides about its own work; the check of the
    // leadership refuses nobody. Throws, and the store has ended, otherwise.
    private async ValueTask<bool> RecoverAsync(StoreRecovery recovery, bool uncertain, bool isCheck = false)
    {
        switch (await recovery.AskAsync(ConfirmAsync, isCheck, closing).ConfigureAwait(false))
        {
            case WindowEndEnum.Confirmed:
                return true;

            case WindowEndEnum.NotConfirming:
                if (!isCheck)
                {
                    var answer = recovery.Reason!;
                    _turn.EndWaits(() => NotConfirmingFailure.OfNewCall(answer));
                    parts.Coordinator.RefuseWaiting(answer);
                }

                return false;

            case WindowEndEnum.Taken:
                throw End(uncertain, "Another master has taken the store.", recovery.Reason);

            default:
                throw End(uncertain, "The store could not be reached within the storage recovery wait.", recovery.Reason);
        }
    }

    private async ValueTask<bool> ConfirmAsync(CancellationToken window)
    {
        try
        {
            var leads = await AttemptAsync(session.ConfirmLeadershipAsync, window).ConfigureAwait(false);
            _unconfirmed = null;
            return leads;
        }
        catch (LatticeException answer) when (answer.Error == LatticeErrorEnum.IndeterminateOutcome)
        {
            _unconfirmed = answer;
            throw;
        }
    }

    // Under the turn, for a group CommitAsync left unsettled, whose callers were told: asks for one more window whether the
    // store holds the group. It sends nothing of the group, so that a write whose caller went on never runs later. Null
    // when the window ended and the store still does not confirm. Throws once the store has ended.
    public async ValueTask<bool?> SettleAsync(UnsettledGroupException unsettled)
    {
        var recovery = unsettled.Recovery;
        recovery.BeginNext();
        while (await RecoverAsync(recovery, uncertain: true).ConfigureAwait(false))
        {
            try
            {
                var holds = await HoldsAsync(unsettled.First, recovery).ConfigureAwait(false);
                if (holds)
                {
                    _state = unsettled.State;
                }

                return holds;
            }
            catch (Exception error)
            {
                recovery.Fail(error);
            }
        }

        return null;
    }

    // Under the turn, once the store confirms again and nothing of the master is left to settle. A child gives a new write
    // the generation it was told last, which a long absence leaves behind: a due one is rotated now and not a generation
    // duration later, true then. When that fails, the next time of the rotation does it; throws once the store has ended.
    public async ValueTask<bool> RotateAfterAbsenceAsync()
    {
        if (!RotationDue)
        {
            return false;
        }

        try
        {
            await AdvanceAsync(Now).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!_ended)
        {
            return false;
        }
    }

    // Under the turn, for the check of the leadership: returns while this session leads, also after taking the leadership
    // back, and at the first answer that the store does not confirm, since writes wait for the turn; throws when the store
    // has ended or the turn was not had in time. True when it rotated the generation (RotateAfterAbsenceAsync).
    public async ValueTask<bool> CheckLeadershipAsync()
    {
        await _turn.EnterAsync(leadershipTime, closing).ConfigureAwait(false);

        try
        {
            if (_ended)
            {
                return false;
            }

            using var recovery = new StoreRecovery(recoveryWait, leadershipTime);
            var wasAway = IsNotConfirming;
            var leads = await RecoverAsync(recovery, uncertain: false, isCheck: true).ConfigureAwait(false);
            return leads && wasAway && await RotateAfterAbsenceAsync().ConfigureAwait(false);
        }
        finally
        {
            Leave();
        }
    }

    private LatticeException End(bool uncertain, string reason, Exception? cause)
    {
        _ended = true;
        _unconfirmed = null;
        return uncertain
            ? new LatticeException(LatticeErrorEnum.IndeterminateOutcome, $"{reason} The write may have committed.", cause)
            : new LatticeException(LatticeErrorEnum.Unavailable, reason, cause);
    }
}
