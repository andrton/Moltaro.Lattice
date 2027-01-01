namespace Moltaro.Lattice.PostgreSql;

// The token that the driver gets for one call in place of the caller's, when something else hangs on that: a wait that ends at
// the token, or the end of a turn of the maintenance connection. Npgsql sends its cancel request on the thread that fires its
// token, and holds that thread until the request is answered. So this one fires on a thread of the pool, once the caller's
// has. A commit needs none: only the driver hangs on its token.
internal sealed class DriverToken : IDisposable
{
    // Never disposed: it has no timer and no link, and the driver may use the token after the call was given up.
    private readonly CancellationTokenSource _source = new();
    private readonly CancellationToken _caller;
    private readonly CancellationTokenRegistration _registration;

    public DriverToken(CancellationToken caller)
    {
        _caller = caller;
        _registration = caller.UnsafeRegister(static state => ((DriverToken)state!).Fire(), this);
    }

    public CancellationToken Token => _source.Token;

    // The caller of a call that was cut can be here before the registration has run.
    public void Dispose()
    {
        _registration.Unregister();
        if (_caller.IsCancellationRequested)
        {
            Fire();
        }
    }

    private void Fire() => _ = FireAsync();

    // What the driver throws at its token reaches nobody, also not as an exception that nobody observed.
    private async Task FireAsync() => await _source.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
}
