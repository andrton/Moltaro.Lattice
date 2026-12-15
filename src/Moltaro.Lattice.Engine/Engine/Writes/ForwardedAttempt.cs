namespace Moltaro.Lattice.Engine.Writes;

// The connection snapshots Settlement before it may know this is a retry.
// The write path calls Observe before releasing input if a join loses its reply.
internal sealed class ForwardedAttempt(Action<Task> retire)
{
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _original;

    public Task Settlement => _settled.Task;

    public void Observe(Task original) => _original = original;

    public void ReleaseInput()
    {
        if (_original is { IsCompleted: false } original)
        {
            _ = SettleAfterAsync(original);
        }
        else
        {
            Settle();
        }
    }

    private async Task SettleAfterAsync(Task original)
    {
        await original.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Settle();
    }

    private void Settle()
    {
        retire(Settlement);
        _settled.SetResult();
    }
}
