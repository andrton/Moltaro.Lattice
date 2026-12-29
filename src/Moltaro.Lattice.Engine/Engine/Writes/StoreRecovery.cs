using Moltaro.Lattice.Storage;

namespace Moltaro.Lattice.Engine.Writes;

// The window of one call of DurableStore: the storage recovery wait from the first failure of the store, not extended by a
// later one. AskAsync is the one place that decides how a window ends. A group whose callers were told goes from one window
// to the next (BeginNext). Used by one call at a time, under the turn of the session
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends").
internal sealed class StoreRecovery(TimeSpan wait, TimeProvider time) : IDisposable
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

    // The next window, right after one has ended. Its first pause goes on from the last one, so that a store that does not
    // confirm for hours is asked no more often, but leaves half of the window for the question.
    public void BeginNext()
    {
        var pause = _window!.Pause;
        _window.Deadline.Dispose();
        _window = new Window(new CancellationTokenSource(wait, time)) { Pause = TimeSpan.FromTicks(Math.Min(pause.Ticks, wait.Ticks / 2)) };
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

    private Window Begin() => _window ??= new Window(new CancellationTokenSource(wait, time));

    private sealed class Window(CancellationTokenSource deadline)
    {
        public CancellationTokenSource Deadline => deadline;
        public TimeSpan Pause { get; set; }
        public Exception? Failure { get; set; }
        public Exception? Answer { get; set; }

        // The pause before the next question, none before the first one of all.
        public TimeSpan NextPause()
        {
            var pause = Pause;
            Pause = pause == TimeSpan.Zero ? FirstPause : TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, LastPause.Ticks));
            return pause;
        }
    }
}
