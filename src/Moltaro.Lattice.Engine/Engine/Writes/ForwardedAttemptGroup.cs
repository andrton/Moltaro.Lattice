using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// A release seals the group of attempts preceding it. Under the connection
// gate each attempt leaves once, after a joined original if necessary.
internal sealed class ForwardedAttemptGroup(Lock gate, Action<ForwardedAttemptGroup, bool> retire)
{
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // A set for one original took the registration to 536 B in Debug,
    // beyond its 512 B charge. Only distinct concurrent joins need a set.
    private Task? _first;
    private HashSet<Task>? _others;

    public ForwardedAttemptGroup? Next { get; set; }
    public int Pending { get; set; }
    public bool Sealed { get; set; }
    public Task Settlement => _settled.Task;

    public void Complete() => _settled.SetResult();

    public void ReleaseInput(Task? original, bool charged)
    {
        if (original is not null && FirstJoin(original))
        {
            _ = SettleAfterAsync(original, charged);
        }
        else
        {
            retire(this, charged);
        }
    }

    // Keep one registration per unfinished original in this group. A later
    // group can report its timeout first and must never cover an earlier one.
    private bool FirstJoin(Task original)
    {
        lock (gate)
        {
            if (original.IsCompleted || ReferenceEquals(original, _first))
            {
                return false;
            }

            if (_first is null && _others is null)
            {
                _first = original;
                return true;
            }

            _others ??= new HashSet<Task>(ReferenceEqualityComparer.Instance);
            return _others.Add(original);
        }
    }

    private async Task SettleAfterAsync(Task original, bool charged)
    {
        await original.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (gate)
        {
            if (ReferenceEquals(original, _first))
            {
                _first = null;
            }
            else
            {
                _others!.Remove(original);
                LockBudget.Trim(_others);
            }
        }

        retire(this, charged);
    }
}
