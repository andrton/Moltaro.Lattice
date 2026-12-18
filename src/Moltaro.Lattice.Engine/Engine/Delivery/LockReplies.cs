using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Delivery;

// Each admitted request brings its reply credit. A refusal at a full
// budget uses one fixed slot and pauses only the receiver until taken.
internal sealed class LockReplies(DeliveryTail tail, MemoryBudget budget, Func<LockReply, ValueTask>? beforeRecord = null)
{
    private readonly Lock _gate = new();
    private readonly Queue<(LockReply Reply, TaskCompletionSource? Taken)> _queue = [];
    private bool _ended;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count;
            }
        }
    }

    public async Task RecordAsync(ValueTask<LockReply> outcome, bool credited)
    {
        var reply = await outcome.ConfigureAwait(false);
        if (beforeRecord is not null)
        {
            await beforeRecord(reply).ConfigureAwait(false);
        }

        TaskCompletionSource? taken = null;
        lock (_gate)
        {
            if (_ended)
            {
                if (credited)
                {
                    budget.Release(LockBudget.ReplyBytes);
                }

                return;
            }

            if (!credited && !budget.TryReserveWithinLimit(LockBudget.ReplyBytes))
            {
                taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _queue.Enqueue((reply, taken));
        }

        tail.Wake();
        if (taken is not null)
        {
            await taken.Task.ConfigureAwait(false);
        }
    }

    public bool TryTake(out LockReply reply)
    {
        (LockReply Reply, TaskCompletionSource? Taken) entry;
        lock (_gate)
        {
            if (!_queue.TryDequeue(out entry))
            {
                reply = default;
                return false;
            }

            LockBudget.Trim(_queue);
        }

        reply = entry.Reply;
        if (entry.Taken is null)
        {
            budget.Release(LockBudget.ReplyBytes);
        }
        else
        {
            entry.Taken.TrySetResult();
        }

        return true;
    }

    public void End()
    {
        lock (_gate)
        {
            _ended = true;
        }

        while (TryTake(out _))
        {
        }
    }
}
