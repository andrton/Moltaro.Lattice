namespace Moltaro.Lattice.Engine.Writes;

// A release seals the group of attempts preceding it. Under the connection
// gate each attempt leaves once, after a joined original if necessary.
internal sealed class ForwardedAttemptGroup(Action<ForwardedAttemptGroup, bool> retire)
{
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ForwardedAttemptGroup? Next { get; set; }
    public int Pending { get; set; }
    public bool Sealed { get; set; }
    public Task Settlement => _settled.Task;

    public void Complete() => _settled.SetResult();

    public void ReleaseInput(Task? original, bool charged)
    {
        if (original is { IsCompleted: false })
        {
            _ = SettleAfterAsync(original, charged);
        }
        else
        {
            retire(this, charged);
        }
    }

    private async Task SettleAfterAsync(Task original, bool charged)
    {
        await original.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        retire(this, charged);
    }
}
