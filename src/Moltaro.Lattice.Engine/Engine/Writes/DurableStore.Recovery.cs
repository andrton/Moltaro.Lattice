using Moltaro.Lattice.Engine.Writes.Calls;
using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine.Writes;

// The windows in which this master takes its store back after a failure (StoreRecovery), and what is done once they end
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends").
internal sealed partial class DurableStore
{
    // Under the turn: takes the leadership back within the window, and carries out for the master how the window ends
    // (StoreRecovery.AskAsync). True once the session leads. False when the store answers and does not confirm: the master
    // goes on, every write that waits has been refused, and the caller decides about its own work; the check of the
    // leadership refuses nobody. Throws, and the store has ended, otherwise. Uncertain: the transaction of the caller may have
    // committed, by its last send when that is given.
    private async ValueTask<bool> RecoverAsync(StoreRecovery recovery, bool uncertain, CommitCall? sent = null, bool isCheck = false)
    {
        var end = await recovery.AskAsync(ConfirmAsync, isCheck, closing).ConfigureAwait(false);

        // The one look when the store ends: a rejection heard by now is the outcome of every write of the group, also one that
        // came after the time of the window was up. One heard later counts for nothing. When the master goes on, CommitAsync looks.
        uncertain &= sent?.Rejection is null;
        switch (end)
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

    private async ValueTask<bool> ConfirmAsync(StoreRecovery recovery, CancellationToken bound)
    {
        try
        {
            var leads = await CallAsync(new LeadershipCall(session), recovery, bound).ConfigureAwait(false);
            var wasAway = _unconfirmed is not null;
            _unconfirmed = null;

            // At the end of an absence, whichever call finds it out. The rotation then waits for the turn, so behind a group that
            // is settled in this one. Only the turn releases, so there is room.
            if (wasAway && leads && RotationDue && _rotation.CurrentCount == 0)
            {
                _rotation.Release();
            }

            return leads;
        }
        catch (LatticeException answer) when (answer.Error == LatticeErrorEnum.IndeterminateOutcome)
        {
            // The store was reached.
            _unconfirmed = answer;
            _turn.Progress.HasStalled = false;
            throw;
        }
    }

    // Under the turn, for a group CommitAsync left unsettled, whose callers were told: asks for one more window whether the
    // store holds the group. It sends nothing of the group, so that a write whose caller went on never runs later. Null
    // when the window ended and the store still does not confirm. Throws once the store has ended.
    public async ValueTask<bool?> SettleAsync(UnsettledGroupException unsettled)
    {
        using var recovery = new StoreRecovery(recoveryWait, leadershipTime, goesOn: true);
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

    // Under the turn, for the check of the leadership: returns while this session leads, also after taking the leadership
    // back, and at the first answer that the store does not confirm, since writes wait for the turn; throws when the store
    // has ended or the turn was not had in time.
    public async ValueTask CheckLeadershipAsync()
    {
        await _turn.EnterAsync(leadershipTime, closing).ConfigureAwait(false);

        try
        {
            if (_ended)
            {
                return;
            }

            using var recovery = new StoreRecovery(recoveryWait, leadershipTime);
            if (_turn.Progress.HasStalled)
            {
                // The time of a lookup passed before this question, and the window that began then went with the lookup.
                recovery.Begin();
            }

            await RecoverAsync(recovery, uncertain: false, isCheck: true).ConfigureAwait(false);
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
