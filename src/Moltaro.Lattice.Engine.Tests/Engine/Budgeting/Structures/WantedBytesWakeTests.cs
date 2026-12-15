using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Structures;

// The waiter of a budget that needs a number of bytes, a load or a piece of a forwarded request on a master,
// records them when it begins to retry (MemoryBudget.BeginRetry(wanted)): a release counts a free for it only
// when those bytes then fit under the limit, and a slot made reusable without bytes counts none. A waiter that
// records no bytes, the child's wait to apply, keeps every free (MemoryBudgetTests). The releases run on a
// thread of their own, as the releases of other threads do.
public sealed class WantedBytesWakeTests
{
    private const long Limit = 64 * 1024;

    private const long Wanted = 4_096;

    [Fact]
    public async Task A_release_after_which_the_wanted_bytes_do_not_fit_counts_no_free_and_the_one_after_which_they_fit_wakes_the_waiter()
    {
        var budget = new MemoryBudget(Limit);
        Assert.True(budget.TryReserve(Limit - Wanted + 2));

        var ticket = budget.BeginRetry(Wanted);
        budget.EndRetry();
        var wait = budget.WhenFreedAfter(ticket);

        try
        {
            await Task.Run(() => budget.Release(1)).WaitAsync(Bound);
            Assert.False(wait.IsCompleted);
            Assert.Equal(ticket, budget.Frees);

            await Task.Run(budget.NoteReusable).WaitAsync(Bound);
            Assert.False(wait.IsCompleted);
            Assert.Equal(ticket, budget.Frees);

            await Task.Run(() => budget.Release(1)).WaitAsync(Bound);
            await wait.WaitAsync(Bound);
            Assert.Equal(ticket + 1, budget.Frees);
        }
        finally
        {
            budget.EndWait();
        }
    }

    [Fact]
    public async Task A_free_that_came_before_the_wait_and_leaves_room_for_the_wanted_bytes_moves_the_count_past_the_ticket()
    {
        var budget = new MemoryBudget(Limit);
        Assert.True(budget.TryReserve(Limit - Wanted + 1));

        var ticket = budget.BeginRetry(Wanted);
        budget.EndRetry();

        try
        {
            await Task.Run(() => budget.Release(1)).WaitAsync(Bound);
            Assert.True(budget.WhenFreedAfter(ticket).IsCompleted);
        }
        finally
        {
            budget.EndWait();
        }
    }
}
