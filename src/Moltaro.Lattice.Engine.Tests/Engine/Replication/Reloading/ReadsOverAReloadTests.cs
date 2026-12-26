using Moltaro.Lattice.Engine.Child.Following;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A read returns the entities of one load, or a code: whichever kind it is, by class or by name, and whenever it begins.
public sealed class ReadsOverAReloadTests
{
    // Of the test without a pause. Each reader keeps a processor busy, and the reloads need one as well.
    private const int Reloads = 8;

    private const int Readers = 2;

    [Theory]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Swept)]
    [InlineData(ReloadMomentEnum.Freed)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.CatchingUp)]
    [InlineData(ReloadMomentEnum.CaughtUp)]
    [InlineData(ReloadMomentEnum.Published)]
    public async Task Reads_of_every_kind_that_begin_at_any_moment_of_a_reload_wait_and_find_the_new_load(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        await reads.ExpectRoundAsync(1);
        using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);

        var waiting = EntryReads.Kinds.ToDictionary(kind => kind, reads.Begin);
        await nodes.WaitingAsync(waiting.Values);
        held.Release();

        foreach (var (kind, read) in waiting)
        {
            EntryReads.ExpectRound(kind, 2, await read.WaitAsync(Bound));
        }

        await nodes.ReloadedAsync();
        await reads.ExpectRoundAsync(2);
    }

    // One read has returned one entry before the reload, the other all of them, so that its next step would only say that
    // there are no more: that step reads nothing of the database for some searches, and is refused all the same.
    [Theory]
    [MemberData(nameof(EntryReads.OfLazyKinds), MemberType = typeof(EntryReads))]
    public async Task An_enumeration_or_a_search_begun_before_a_reload_ends_with_Unavailable_at_every_further_step(string kind)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var begun = reads.Start(kind);
        using var complete = reads.Start(kind);
        Assert.True(begun.MoveNext());
        for (var step = 0; step < EntryReads.CountOf(kind); step++)
        {
            Assert.True(complete.MoveNext());
        }

        var returned = begun.Current;
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Marked);
        await ExpectBothEndedAsync();

        held.Release();
        await nodes.ReloadedAsync();
        await ExpectBothEndedAsync();
        await ExpectBothEndedAsync();
        Assert.Equal(1, ReloadSchema.RoundOf(returned));

        async Task ExpectBothEndedAsync()
        {
            await EntryReads.ExpectEndedAsync(kind, begun);
            await EntryReads.ExpectEndedAsync(kind, complete);
        }
    }

    // The first step it is asked for comes after the reload.
    [Theory]
    [MemberData(nameof(EntryReads.OfLazyKinds), MemberType = typeof(EntryReads))]
    public async Task An_enumeration_or_a_search_begun_before_a_reload_that_is_not_asked_until_after_it_ends_with_Unavailable_too(string kind)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        using var begun = new EntryReads(nodes.Child).Start(kind);
        Assert.True(begun.MoveNext());

        await nodes.LoseTooMuchAsync();
        await nodes.ReloadedAsync();

        await EntryReads.ExpectEndedAsync(kind, begun);
        await EntryReads.ExpectEndedAsync(kind, begun);
    }

    // The probe that found reads of freed memory in an earlier form of the reload, with every kind of read.
    [Fact]
    public async Task Reads_of_every_kind_without_a_pause_over_eight_reloads_find_whole_loads_and_never_an_older_one_after_a_newer()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        var singles = EntryReads.SingleKinds.ToHashSet();
        var waited = 0;
        var stop = false;
        var readers = Enumerable.Range(0, Readers).Select(reader => OwnThread.Run(() =>
        {
            var seen = 0L;
            var kinds = EntryReads.Kinds.ToArray();
            for (var turn = reader * kinds.Length / Readers; !Volatile.Read(ref stop); turn++)
            {
                var kind = kinds[turn % kinds.Length];
                var ended = nodes.StepsAt(ReloadStepEnum.Swept);
                try
                {
                    var round = EntryReads.OneRound(kind, reads.Read(kind));

                    // No load ends while a read is inside: one over the end of a load and the next Ready has waited between them.
                    if (nodes.StepsAt(ReloadStepEnum.Published) > ended)
                    {
                        Interlocked.Increment(ref waited);
                    }

                    Assert.True(round >= seen, $"The read '{kind}' found the round {round} after a read had found the round {seen}.");
                    seen = round;
                }
                catch (LatticeException failure) when (failure.Error == LatticeErrorEnum.Unavailable && !singles.Contains(kind))
                {
                    // A read of many steps that the reload ended.
                }
            }

            return seen;
        })).ToArray();

        try
        {
            for (var reload = 1; reload <= Reloads; reload++)
            {
                await nodes.LoseTooMuchAsync();
                await nodes.ReloadedAsync(reload);
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
        }

        Assert.All(await Task.WhenAll(readers).WaitAsync(Bound), seen => Assert.InRange(seen, 1, nodes.Round));
        Assert.True(waited > 0, "No read waited for a reload, so the test did not meet its moment.");
    }
}
