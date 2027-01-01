using System.Threading.Channels;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Persistence;

// The saved base read on a task of its own into two runs (BaseRun) that alternate with the placer
// (docs/design/checkpoint-and-load.md, "Fast loading", 1). A run belongs to one side at a time: the reader
// fills it and hands it over full, the placer hands it back empty (Placed); the two channels carry that
// hand-over, and nothing else is shared. Disposal stops a reader that has not ended and waits for it before it
// releases the runs, so that no row is read into a run released.
internal sealed class BaseRuns : IAsyncDisposable
{
    private readonly BaseRun _first;

    private readonly BaseRun _second;

    private readonly Channel<BaseRun> _empty = Channel.CreateUnbounded<BaseRun>(new() { SingleReader = true, SingleWriter = true });

    private readonly Channel<BaseRun> _full = Channel.CreateUnbounded<BaseRun>(new() { SingleReader = true, SingleWriter = true });

    private readonly CancellationTokenSource _call;

    private readonly Task _reading;

    // Starts to read the base of the session; BudgetRefusedException when the budget cannot hold the runs. The provider gets
    // the token of the call of the recovery itself: one linked to it would fire only after it, and the session could be closed
    // between the two (Writes.Calls.CallToken).
    public BaseRuns(ILatticePersistenceSession session, MemoryBudget budget, CancellationTokenSource call)
    {
        _call = call;
        _first = new BaseRun(budget);
        try
        {
            _second = new BaseRun(budget);
        }
        catch
        {
            _first.Dispose();
            throw;
        }

        _empty.Writer.TryWrite(_first);
        _empty.Writer.TryWrite(_second);
        _reading = Task.Run(() => ReadAsync(session, call.Token), CancellationToken.None);
    }

    // The next run read, or null once the reader completed the channel of full runs; what the reading threw,
    // if it failed.
    public async ValueTask<BaseRun?> NextAsync(CancellationToken cancellationToken)
    {
        if (await _full.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) && _full.Reader.TryRead(out var run))
        {
            return run;
        }

        await _reading.ConfigureAwait(false);
        return null;
    }

    // Hands a run placed back to the reader, empty.
    public void Placed(BaseRun run)
    {
        run.Clear();
        _empty.Writer.TryWrite(run);
    }

    public async ValueTask DisposeAsync()
    {
        // The placer left before the reader had ended, so the recovery has failed. After a base read whole the journal is read
        // with the same token.
        if (!_reading.IsCompleted)
        {
            // What a callback of the provider throws at the token reaches nobody, and the reader is waited for all the same.
            await _call.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await _reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _first.Dispose();
        _second.Dispose();
    }

    private async Task ReadAsync(ILatticePersistenceSession session, CancellationToken cancellationToken)
    {
        try
        {
            var run = await _empty.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            await foreach (var row in session.ReadBaseAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!run.Fits(row))
                {
                    _full.Writer.TryWrite(run);
                    run = await _empty.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }

                run.Add(row);
            }

            if (run.Count != 0)
            {
                _full.Writer.TryWrite(run);
            }
        }
        finally
        {
            _full.Writer.TryComplete();
        }
    }
}
