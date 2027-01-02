using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

// A release seals the group of attempts preceding it. Under the gate of
// Locks.ConnectionHoldings each attempt leaves once, after a joined original if necessary.
internal sealed class ForwardedAttemptGroup(Lock gate, Action<ForwardedAttemptGroup, bool> retire)
{
    private TaskCompletionSource? _settled;

    // A set for one original took the registration to 536 B in Debug,
    // beyond its 512 B charge. Only distinct concurrent joins need a set.
    private Task? _first;
    private HashSet<Task>? _others;

    public ForwardedAttemptGroup? Next { get; set; }
    public int Pending { get; set; }
    public bool Sealed { get; set; }
    public bool Reusable { get; private set; }

    public Task Settlement
    {
        get
        {
            lock (gate)
            {
                if (Reusable)
                {
                    return Task.CompletedTask;
                }

                _settled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _settled.Task;
            }
        }
    }

    // Under the gate, like Complete.
    public void Register()
    {
        Reusable = false;
        Pending++;
    }

    // A group that ever issued a task is never reused.
    public void Complete()
    {
        _others = null;
        _settled?.SetResult();
        Reusable = _settled is null;
    }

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
