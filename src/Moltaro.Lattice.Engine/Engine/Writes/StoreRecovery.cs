using System.Diagnostics.CodeAnalysis;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Writes;

// The window of one call of DurableStore: the storage recovery wait from the end of the first attempt that failed. It decides
// what the callers are told, and AskAsync how it ends. The silence of the store (AttemptProgress.SilentSince) is as long, goes
// on over the ends of windows and ends the master. A group whose callers were told has one window after another, of which each
// but the first goes on (goesOn). Used under the turn by one thread at a time: while a call is waited for, by that call
// (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends").
internal sealed class StoreRecovery(TimeSpan wait, TimeProvider time, AttemptProgress progress, bool goesOn = false) : IDisposable
{
    // The first pause and the longest. The longest bounds how late a store that has come back is noticed; a
    // shorter one only adds attempts.
    private static readonly TimeSpan FirstPause = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LastPause = TimeSpan.FromSeconds(1);

    // Null until the window begins, so that a call that succeeds makes none.
    private CancellationTokenSource? _window;
    private Exception? _failure;
    private Exception? _answer;

    // The end of a silence that began before this window, null without one. One that begins in the window does not end before it.
    private CancellationTokenSource? _silence = progress.SilentSince is { } since
        ? new CancellationTokenSource(PeerDeadline.TimerDelay(wait - time.GetElapsedTime(since)), time)
        : null;

    // Before the next question: none before the first one of all. A window that goes on begins with the longest pause, so
    // that a store that does not confirm for hours is asked no more often, but leaves half of a short window for the question.
    private TimeSpan _pause = goesOn ? TimeSpan.FromTicks(Math.Min(LastPause.Ticks, wait.Ticks / 2)) : TimeSpan.Zero;

    // Cancelled once the wait has passed; never cancelled before the window begins. Armed once, it reads no clock when it
    // ends, so on the system clock it may end up to a millisecond early.
    public CancellationToken Deadline => _window?.Token ?? CancellationToken.None;

    // What explains the end of the window: the last answer of the store that it does not confirm, or without one the last
    // failure.
    public Exception? Reason => _answer ?? _failure;

    private bool SilenceIsOver => _silence is { IsCancellationRequested: true };

    // At the end of an attempt without a word of the store, also while its call is still out: only the first one begins the
    // window, and the silence.
    public void Miss()
    {
        Begin();
        progress.SilentSince ??= time.GetTimestamp();
    }

    // At a word of the store: the answer to a call that was still waited for, or a report of progress in its attempt.
    public void Hear()
    {
        progress.SilentSince = null;
        _silence?.Dispose();
        _silence = null;
    }

    // At a failure of the store.
    public void Fail(Exception failure)
    {
        Begin();

        // The end of the window itself, or of the silence, says nothing about the store.
        if (failure is not OperationCanceledException || !(_window.IsCancellationRequested || SilenceIsOver))
        {
            _failure = failure;
        }
    }

    // Asks whether the session leads until it does, the window ends or the silence of the store is over, with a pause between
    // two questions, doubled each time. With untilAnAnswer the first answer that the store does not confirm ends the window as
    // well. The question begins the window when its attempt ends, as every call does.
    public async ValueTask<WindowEndEnum> AskAsync(Func<StoreRecovery, CancellationToken, ValueTask<bool>> leads, bool untilAnAnswer,
        CancellationToken closing)
    {
        if (goesOn)
        {
            Begin();
        }

        // No question goes out once the close has begun, or the window or the silence has ended.
        while (!closing.IsCancellationRequested && !SilenceIsOver)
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

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(closing, Deadline, _silence?.Token ?? CancellationToken.None);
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
                // Also when it comes because the window ended.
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

    public void Dispose()
    {
        _window?.Dispose();
        _silence?.Dispose();
    }

    [MemberNotNull(nameof(_window))]
    private void Begin() => _window ??= new CancellationTokenSource(wait, time);

    private TimeSpan NextPause()
    {
        var next = _pause;
        _pause = next == TimeSpan.Zero ? FirstPause : TimeSpan.FromTicks(Math.Min(next.Ticks * 2, LastPause.Ticks));
        return next;
    }
}
