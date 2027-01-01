using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes.UnlistedDeleteMaster;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Checkpoints;

// The IDs of deletes that a checkpoint collects while it reads the journal take memory of the instance, in the budget, until
// the read has ended, also when it was given up (docs/design/checkpoint-and-load.md, "Checkpoint").
public sealed class CollectedIdsMemoryTests
{
    [Fact]
    public async Task What_a_read_of_the_journal_has_collected_stays_charged_after_it_was_given_up_and_goes_back_once_it_ends()
    {
        const int Collected = 100;
        const long Page = UnsavedChanges.PageIds;
        var provider = new ControlledProvider();
        var clock = new ControlledTime();
        await using var master = await UnlistedDeleteMaster.OpenAsync(provider, attempt: Attempt, time: clock);
        await FillThePageAsync(master, provider);
        using (FillTheBudget(master))
        {
            await DeleteAsync(master, provider, Page + 1, Page + 1);
        }

        // The read begins at the first delete without room for its ID, and collects those behind it as well.
        await DeleteEachAsync(master, provider, Page + 2, Page + Collected + 1);
        Assert.NotNull(master.UnlistedSince);

        var before = master.Budget.Charged;
        var atFirst = 0L;
        var entries = 0;
        var read = new StuckCall("a read of the journal", ignoresToken: true, BlockedThreadEnum.None);
        provider.ReadingEntry = cancellationToken =>
        {
            entries++;
            atFirst = entries == 1 ? master.Budget.Charged : atFirst;
            return entries <= Collected ? Task.CompletedTask : read.HoldAsync(cancellationToken);
        };
        try
        {
            var checkpoint = master.CheckpointAsync();
            await read.BegunAsync();
            var whileReading = master.Budget.Charged - atFirst;
            Assert.True(whileReading >= Collected * sizeof(long), $"The read holds {Collected} IDs, and only {whileReading} bytes more are charged.");

            await GiveUpAsync(checkpoint, clock);
            var givenUp = master.Budget.Charged - before;
            Assert.True(givenUp >= Collected * sizeof(long), $"The read that was given up is still out, and only {givenUp} bytes of it are charged.");

            await ReturnAsync(read);
            await Eventually.HoldsAsync(() => provider.BaseCallsOut == 0 && master.Budget.Charged <= before,
                () => $"The read that was given up has returned, and {master.Budget.Charged - before} bytes more than before it are charged.");
        }
        finally
        {
            read.Return();
        }
    }

    // Passes the attempt of the read and the one more that the engine waits for it.
    private static async Task GiveUpAsync(Task checkpoint, ControlledTime clock)
    {
        for (var attempts = 0; attempts < 2 && !checkpoint.IsCompleted; attempts++)
        {
            await Eventually.HoldsAsync(() => checkpoint.IsCompleted || clock.HasTimerDueIn(Attempt),
                () => $"The checkpoint waits for its read of the journal after {attempts} attempts. The clock: {clock.Describe()}.");
            clock.Advance(Attempt);
            clock.DeliverDueTimers();
        }

        Assert.NotNull(await Eventually.EndsAsync(checkpoint));
    }
}
