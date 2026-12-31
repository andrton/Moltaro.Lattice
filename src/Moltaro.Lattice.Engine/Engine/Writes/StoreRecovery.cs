using System.Diagnostics.CodeAnalysis;

namespace Moltaro.Lattice.Engine.Writes;

// The window of one call of DurableStore: the storage recovery wait from the end of the first attempt that failed, not
// extended by a later one. AskAsync is the one place that decides how a window ends. A group whose callers were told has one
// window after another, of which each but the first goes on (goesOn). Used under the turn of the session, by one thread at a
// time: while a call of the session is waited for, by that call (docs/design/milestone-1-engine-contract.md, "How a failure
// of the store ends").
internal sealed class StoreRecovery(TimeSpan wait, TimeProvider time, bool goesOn = false) : IDisposable
{
    // The first pause and the longest. The longest bounds how late a store that has come back is noticed; a
    // shorter one only adds attempts.
    private static readonly TimeSpan FirstPause = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LastPause = TimeSpan.FromSeconds(1);

    // Null until the window begins, so that a call that succeeds makes none.
    private CancellationTokenSource? _window;
    private Exception? _failure;
    private Exception? _answer;

    // Before the next question: none before the first one of all. A window that goes on begins with the longest pause, so
    // that a store that does not confirm for hours is asked no more often, but leaves half of a short window for the question.
    private TimeSpan _pause = goesOn ? TimeSpan.FromTicks(Math.Min(LastPause.Ticks, wait.Ticks / 2)) : TimeSpan.Zero;

    // Cancelled once the wait has passed; never cancelled before the window begins. Armed once, it reads no clock when it
    // ends, so on the system clock it may end up to a millisecond early.
    public CancellationToken Deadline => _window?.Token ?? CancellationToken.None;

    // What explains the end of the window: the last answer of the store that it does not confirm, or without one the last
    // failure.
    public Exception? Reason => _answer ?? _failure;

    // At the end of an attempt, also while its call is still out, and at a failure: only the first one begins the window.
    [MemberNotNull(nameof(_window))]
    public void Begin() => _window ??= new CancellationTokenSource(wait, time);

    // At a failure of the store.
    public void Fail(Exception failure)
    {
        Begin();

        // The end of the window itself says nothing about the store.
        if (failure is not OperationCanceledException || !_window.IsCancellationRequested)
        {
            _failure = failure;
        }
    }

    // Asks whether the session leads until it does or the window ends, with a pause between two questions, doubled each
    // time. With untilAnAnswer the first answer that the store does not confirm ends the window as well. The question
    // begins the window when its attempt ends, as every call does.
    public async ValueTask<WindowEndEnum> AskAsync(Func<StoreRecovery, CancellationToken, ValueTask<bool>> leads, bool untilAnAnswer,
        CancellationToken closing)
    {
        if (goesOn)
        {
            Begin();
        }

        // No question goes out once the close has begun or the window has ended.
        while (!closing.IsCancellationRequested)
        {
            var ended = Deadline.IsCancellationRequested;
            if (_answer is not null && (untilAnAnswer || ended))
            {
                return WindowEndEnum.NotConfirming;
            }

            if (ended)
            {
                return WindowEndEnum.NotReached;
            }

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(Deadline, closing);
            try
            {
                var pause = NextPause();
                if (pause > TimeSpan.Zero)
                {
                    await Task.Delay(pause, time, waiting.Token).ConfigureAwait(false);
                }

                return await leads(this, waiting.Token).ConfigureAwait(false) ? WindowEndEnum.Confirmed : WindowEndEnum.Taken;
            }
            catch (LatticeException answer) when (answer.Error == LatticeErrorEnum.IndeterminateOutcome)
            {
                // The only failure that says the store was reached (ILatticePersistenceSession.ConfirmLeadershipAsync), also
                // when it comes because the window ended.
                Begin();
                _answer = answer;
            }
            catch (Exception failure)
            {
                Fail(failure);
            }
        }

        return WindowEndEnum.NotReached;
    }

    public void Dispose() => _window?.Dispose();

    private TimeSpan NextPause()
    {
        var next = _pause;
        _pause = next == TimeSpan.Zero ? FirstPause : TimeSpan.FromTicks(Math.Min(next.Ticks * 2, LastPause.Ticks));
        return next;
    }
}
