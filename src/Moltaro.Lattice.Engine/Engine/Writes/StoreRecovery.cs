using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine.Writes;

// The window of one call of DurableStore: the storage recovery wait from the first failure of the store, not extended by a
// later one. AskAsync is the one place that decides how a window ends. A group whose callers were told has one window
// after another, of which each but the first goes on (goesOn). Used by one call at a time, under the turn of the session
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends").
internal sealed class StoreRecovery(TimeSpan wait, TimeProvider time, bool goesOn = false) : IDisposable
{
    // The first pause and the longest. The longest bounds how late a store that has come back is noticed; a
    // shorter one only adds attempts.
    private static readonly TimeSpan FirstPause = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LastPause = TimeSpan.FromSeconds(1);

    // Null until the first failure, so that a call that succeeds makes none.
    private Window? _window;

    // Cancelled once the wait has passed; never cancelled before the first failure. Armed once, it reads no clock when it
    // ends, so on the system clock it may end up to a millisecond early.
    public CancellationToken Deadline => _window?.Deadline.Token ?? CancellationToken.None;

    // What explains the end of the window: the last answer of the store that it does not confirm, or without one the last
    // failure.
    public Exception? Reason => _window?.Answer ?? _window?.Failure;

    // At a failure of the store: starts the window, at the first one only.
    public void Fail(Exception failure)
    {
        var window = Begin();

        // The end of the window itself says nothing about the store.
        if (failure is not OperationCanceledException || !window.Deadline.IsCancellationRequested)
        {
            window.Failure = failure;
        }
    }


    // Asks whether the session leads until it does or the window ends, with a pause between two questions, doubled each
    // time. With untilAnAnswer the first answer that the store does not confirm ends the window as well.
    public async ValueTask<WindowEndEnum> AskAsync(Func<CancellationToken, ValueTask<bool>> leads, bool untilAnAnswer, CancellationToken closing)
    {
        var window = Begin();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(window.Deadline.Token, closing);
        while (true)
        {
            try
            {
                var pause = window.NextPause();
                if (pause > TimeSpan.Zero)
                {
                    await Task.Delay(pause, time, waiting.Token).ConfigureAwait(false);
                }

                return await leads(waiting.Token).ConfigureAwait(false) ? WindowEndEnum.Confirmed : WindowEndEnum.Taken;
            }
            catch (LatticeException answer) when (answer.Error == LatticeErrorEnum.IndeterminateOutcome)
            {
                // The only failure that says the store was reached (ILatticePersistenceSession.ConfirmLeadershipAsync), also
                // when it comes because the window ended.
                window.Answer = answer;
            }
            catch (Exception failure)
            {
                Fail(failure);
            }

            if (closing.IsCancellationRequested)
            {
                return WindowEndEnum.NotReached;
            }

            if (window.Answer is not null && (untilAnAnswer || waiting.IsCancellationRequested))
            {
                return WindowEndEnum.NotConfirming;
            }

            if (waiting.IsCancellationRequested)
            {
                return WindowEndEnum.NotReached;
            }
        }
    }

    public void Dispose() => _window?.Deadline.Dispose();

    private Window Begin() => _window ??= new Window(new CancellationTokenSource(wait, time), PauseAtFirst());

    // None before the first question of all. A window that goes on begins with the longest pause, so that a store that does
    // not confirm for hours is asked no more often, but leaves half of a short window for the question.
    private TimeSpan PauseAtFirst() => goesOn ? TimeSpan.FromTicks(Math.Min(LastPause.Ticks, wait.Ticks / 2)) : TimeSpan.Zero;

    private sealed class Window(CancellationTokenSource deadline, TimeSpan pause)
    {
        private TimeSpan _pause = pause;

        public CancellationTokenSource Deadline => deadline;
        public Exception? Failure { get; set; }
        public Exception? Answer { get; set; }

        // The pause before the next question.
        public TimeSpan NextPause()
        {
            var next = _pause;
            _pause = next == TimeSpan.Zero ? FirstPause : TimeSpan.FromTicks(Math.Min(next.Ticks * 2, LastPause.Ticks));
            return next;
        }
    }
}
