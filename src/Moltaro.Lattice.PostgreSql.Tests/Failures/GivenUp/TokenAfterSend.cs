namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// Fires a token on the thread of the caller when the driver has sent a command and not yet registered on its own token to wait
// for the answer: there its metrics tell of the bytes (NpgsqlWriteBuffer.Flush and NpgsqlDataReader.NextResult in Npgsql
// 10.0.3). What the firing starts on other threads waits until this is disposed, as on a machine that goes on with the caller.
// When the driver sends on another thread the token does not fire, so a test asserts that it has.
internal sealed class TokenAfterSend : IDisposable
{
    private readonly DriverMetrics _metrics;
    private readonly CancellationTokenSource _token;
    private readonly Action? _beforehand;

    // Goes with the work that the firing starts, and holds its thread as that begins.
    private readonly AsyncLocal<Task?> _held;
    private readonly TaskCompletionSource _disposed = new();

    // The commands that begin before the one that counts is sent; negative once it was.
    private int _before;

    // The thread on which that one began.
    private int _caller;

    // The command of the number given, counted from now on over the connections whose connection string has the settings.
    public TokenAfterSend(string settings, int command, CancellationTokenSource token, Action? beforehand = null)
    {
        _before = command;
        _token = token;
        _beforehand = beforehand;
        _held = new(Hold);
        _metrics = new DriverMetrics(settings, Began, _ => Wrote());
    }

    public void Dispose()
    {
        _metrics.Dispose();
        _disposed.SetResult();
    }

    private void Began(int change)
    {
        if (change > 0 && Interlocked.Decrement(ref _before) == 0)
        {
            _caller = Environment.CurrentManagedThreadId;
        }
    }

    private void Wrote()
    {
        if (Interlocked.CompareExchange(ref _before, -1, 0) != 0 || Environment.CurrentManagedThreadId != _caller)
        {
            return;
        }

        _beforehand?.Invoke();
        _held.Value = _disposed.Task;
        _token.Cancel();
        _held.Value = null;
    }

    private void Hold(AsyncLocalValueChangedArgs<Task?> change)
    {
        if (change is { ThreadContextChanged: true, CurrentValue: { } disposed } && Environment.CurrentManagedThreadId != _caller)
        {
            disposed.Wait();
        }
    }
}
