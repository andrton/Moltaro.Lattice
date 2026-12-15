using System.Threading.Channels;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Persistence;

// The saved base read on a task of its own into two runs (BaseRun), so that recovery places one run while
// the next is read: one reader and one placer, as established loaders stream a snapshot past the thread
// that inserts it (docs/design/checkpoint-and-load.md, "Fast loading"). The two overlap because a reopen
// spends about as long waiting for the rows of the store as placing them; one after the other, a run
// placed is a run the store does not send meanwhile.
//
// Ownership. A run belongs to one side at a time: the reader fills it and hands it over full; the placer
// places it and hands it back empty (Placed). The two channels carry that hand-over, and nothing else
// is shared. The reader ends by completing the channel of full runs; what it threw comes to the placer
// from its task (NextAsync). Disposal stops the reader and waits for it before it releases the runs, so
// that no row is read into a run released.
internal sealed class BaseRuns : IAsyncDisposable
{
    private readonly BaseRun _first;

    private readonly BaseRun _second;

    private readonly Channel<BaseRun> _empty = Channel.CreateUnbounded<BaseRun>(new() { SingleReader = true, SingleWriter = true });

    private readonly Channel<BaseRun> _full = Channel.CreateUnbounded<BaseRun>(new() { SingleReader = true, SingleWriter = true });

    private readonly CancellationTokenSource _stop;

    private readonly Task _reading;

    // Starts to read the base of the session; BudgetRefusedException when the budget cannot hold the runs.
    public BaseRuns(ILatticePersistenceSession session, MemoryBudget budget, CancellationToken cancellationToken)
    {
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
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _reading = Task.Run(() => ReadAsync(session, _stop.Token), CancellationToken.None);
    }

    // The next run read, or null after the last; what the reading threw, if it failed.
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
        await _stop.CancelAsync().ConfigureAwait(false);
        await _reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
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
