using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

// An answer that the caller of the session consumes row by row (StoreConnection.StartReadAsync). Each step returns when the
// token fires, whatever the driver does, and the connection then ends once the driver is done with that step.
internal sealed class StoreRows(StoreConnection connection, NpgsqlDataReader reader, DriverToken driving, CancellationToken token)
    : IAsyncDisposable
{
    public NpgsqlDataReader Reader => reader;

    // For what reads on within a step.
    public CancellationToken Driving => driving.Token;

    public ValueTask<bool> ReadAsync() => StepAsync(new ValueTask<bool>(reader.ReadAsync(driving.Token)));

    // A step whose rows are in the buffer of the driver costs nothing more, and none changes the thread.
    public ValueTask<T> StepAsync<T>(ValueTask<T> step) => step.IsCompleted ? step : new(WaitAsync(step.AsTask()));

    public async ValueTask DisposeAsync()
    {
        using var ending = driving;

        // The driver may still be in a step, with the reader.
        if (connection.IsLetGo)
        {
            return;
        }

        try
        {
            await connection.UntilTokenAsync(ReadRestAsync(), token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller has what it read, or a failure of its own. Npgsql closes the reader with a connection that ended,
            // and a call on it then throws. A connection that ends here is found by its next use.
        }
    }

    private async Task<T> WaitAsync<T>(Task<T> step)
    {
        await connection.UntilTokenAsync(step, token).ConfigureAwait(false);
        return await step.ConfigureAwait(false);
    }

    // Much may be unread. The disposal of the reader would read it without the token, for as long as a silent network lasts.
    private async Task ReadRestAsync()
    {
        await using (reader.ConfigureAwait(false))
        {
            await reader.NextResultAsync(driving.Token).ConfigureAwait(false);
        }
    }
}
