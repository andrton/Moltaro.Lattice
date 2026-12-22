namespace Moltaro.Lattice.Engine.Writes;

// The token of calls to the persistence session. The token given ends it on a thread of the pool, never on the thread
// that cancels the token given: a provider may block in the token's callback, as Npgsql does while it sends its cancel
// request (milestone-1-engine-contract.md, "How a failure of the store ends"), and that thread may be the close's, the
// application's or one that runs other callbacks. A timer, whose thread blocks alone, ends it at once (Cancel, timer).
internal sealed class SessionCancellation : IDisposable
{
    // Never disposed: it has no timer and no link, and a cancel queued before the call ended may run after it.
    private readonly CancellationTokenSource _source = new();
    private readonly CancellationTokenRegistration _given;
    private readonly CancellationTokenRegistration _timer;

    public SessionCancellation(CancellationToken given, CancellationToken timer = default)
    {
        _given = given.UnsafeRegister(static state => ThreadPool.UnsafeQueueUserWorkItem(
            static source => source.Cancel(), (CancellationTokenSource)state!, preferLocal: false), _source);
        _timer = timer.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _source);
    }

    public CancellationToken Token => _source.Token;

    public void Cancel() => _source.Cancel();

    public void Dispose()
    {
        _given.Dispose();
        _timer.Dispose();
    }
}
