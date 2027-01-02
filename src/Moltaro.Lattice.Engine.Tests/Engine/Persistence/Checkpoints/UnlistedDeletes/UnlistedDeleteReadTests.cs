using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Engine.Writes.Journaling;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes.UnlistedDeleteMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes;

// A checkpoint reads the journal from UnlistedSince in reads of a page of positions (UnsavedChanges.PageIds), each
// under a deadline that each entry arms again, and saves the IDs of the deletes of each read before the next; the
// base moves only after the last of them is saved (docs/design/checkpoint-and-load.md, "Checkpoint"). Each test
// fills the page the master opened with and deletes from there one key at a time, the first while the budget is
// full, so that each read of the span from UnlistedSince holds a delete at every position.
public sealed class UnlistedDeleteReadTests
{
    private const long Page = UnsavedChanges.PageIds;

    private const int Pieces = 8 * UnsavedChanges.PageIds;

    [Fact]
    public async Task The_base_moves_only_after_the_last_read_is_saved_and_a_save_of_an_earlier_read_moves_neither_the_base_nor_UnlistedSince_nor_the_retained_journal()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, stored: Pieces);
        var (since, deleted) = await DeleteSpanAsync(master, provider, reads: 3);
        var based = provider.Head.BaseSequence;
        var moves = provider.Moves.Count;
        var reads = provider.JournalReads.Count;

        // The test store keeps the journal from its base position: that position is where its retained journal starts.
        // UnlistedSince is taken by the checkpoint or kept, never moved past a read that is saved.
        var seen = new List<(ulong Base, ulong? Unlisted, int Moves)>();
        provider.Saving = (_, _) =>
        {
            seen.Add((provider.Head.BaseSequence, master.UnlistedSince, provider.Moves.Count));
            return Task.CompletedTask;
        };
        var savesAtTheMove = -1;
        provider.Moved = () => savesAtTheMove = provider.Saves.Count;

        var saved = await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Equal(3, provider.JournalReads.Count - reads);
        Assert.True(seen.Count >= 3, "The reads were not saved one by one.");
        Assert.All(seen, state => Assert.Equal((based, moves), (state.Base, state.Moves)));
        Assert.All(seen, state => Assert.True(state.Unlisted is null || state.Unlisted == since, "A save moved UnlistedSince."));
        Assert.Equal(provider.Saves.Count, savesAtTheMove);
        Assert.Equal(saved.Position, provider.Head.BaseSequence);
        Assert.Equal(0, RowsOf(provider, deleted));
        Assert.Null(master.UnlistedSince);
    }

    [Fact]
    public async Task A_checkpoint_that_fails_after_the_first_of_three_reads_is_saved_gives_back_UnlistedSince_and_the_next_reads_the_span_again_and_removes_its_first_rows_again_without_harm()
    {
        var provider = new ControlledProvider();
        var deletedKeys = Page + (3 * Page);
        await using (var master = await OpenAsync(provider, stored: Pieces))
        {
            var (since, deleted) = await DeleteSpanAsync(master, provider, reads: 3);
            var based = provider.Head.BaseSequence;
            var saves = provider.Saves.Count;
            provider.Saving = (count, _) => count == saves + 1
                ? Task.FromException(new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the save."))
                : Task.CompletedTask;

            await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync().WaitAsync(Bound));

            provider.Saving = null;
            var first = Assert.Single(provider.Saves.Skip(saves)).Removed;
            Assert.Equal(Page, first.Length);
            Assert.Equal(0, RowsOf(provider, first));
            Assert.Equal(deleted.Count - first.Length, RowsOf(provider, deleted));
            Assert.Equal(since, master.UnlistedSince);
            Assert.Equal(based, provider.Head.BaseSequence);
            var reads = provider.JournalReads.Count;

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Equal(since - 1, provider.JournalReads[reads].After);
            Assert.Equal(3, provider.JournalReads.Count - reads);
            Assert.Null(master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, deleted));
            Assert.Equal(Pieces - deleted.Count, provider.Base.Count);
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Equal(Keys(deletedKeys + 1, Pieces), StoredKeys(reopened, Pieces));
    }

    // The span is of deletes that are all unlisted, so that the pages of deleted IDs are full and the delete committed
    // during the first save, after the take, is unlisted too.
    [Fact]
    public async Task A_delete_committed_between_two_reads_is_removed_by_that_checkpoint_or_left_unlisted_for_the_next_and_is_never_lost()
    {
        var provider = new ControlledProvider();
        var late = Page + (2 * Page) + 1;
        var deleted = new List<long>();
        await using (var master = await OpenAsync(provider, stored: Pieces))
        {
            deleted.AddRange(await FillThePageAsync(master, provider));
            deleted.AddRange(await DeleteUnlistedAsync(master, provider, Page + 1, 3 * Page));
            Assert.Equal(1, UnsavedPages(master));
            var saves = provider.Saves.Count;
            (ulong Position, long[] RootIds) between = (0, []);
            provider.Saving = async (count, _) =>
            {
                if (count == saves)
                {
                    using (FillTheBudget(master))
                    {
                        between = await DeleteAsync(master, provider, late, late);
                    }
                }
            };

            await master.CheckpointAsync().WaitAsync(Bound);

            provider.Saving = null;
            Assert.NotEqual(0UL, between.Position);
            Assert.True(RowsOf(provider, between.RootIds) == 0 || master.UnlistedSince <= between.Position,
                "The delete committed between two reads is neither removed nor unlisted.");
            deleted.AddRange(between.RootIds);

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Null(master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, deleted));
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Equal(Keys(late + 1, Pieces), StoredKeys(reopened, Pieces));
    }

    // The test store takes 0.6 of the attempt timeout of the checkpoint's clock to read a page of positions, and as
    // long for each save: a read of one page ends within its own deadline, and a read with the save before it, as the
    // span of three pages, takes longer than one attempt timeout.
    [Fact]
    public async Task Each_read_has_its_own_deadline_so_a_span_whose_reads_each_end_within_the_attempt_timeout_and_together_take_longer_is_saved()
    {
        var attempt = TimeSpan.FromSeconds(2);
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, stored: Pieces, attempt: attempt, time: time);
        var (_, deleted) = await DeleteSpanAsync(master, provider, reads: 3);
        provider.Reading = cancellationToken =>
        {
            var (after, through) = provider.JournalReads[^1];
            return ElapseAsync(time, attempt * 0.6 * (through - after) / Page, cancellationToken);
        };
        provider.Saving = (_, cancellationToken) => ElapseAsync(time, attempt * 0.6, cancellationToken);
        var started = time.GetTimestamp();

        await master.CheckpointAsync().WaitAsync(Bound);

        Assert.True(time.GetElapsedTime(started) > attempt, "The span was read within one attempt timeout.");
        Assert.Null(master.UnlistedSince);
        Assert.Equal(0, RowsOf(provider, deleted));
        Assert.Equal(Pieces - deleted.Count, provider.Base.Count);
    }

    // The test store yields each of the four entries of one read 0.4 of the attempt timeout of the checkpoint's clock
    // after the one before: each comes within the timeout, and the read takes longer than it.
    [Fact]
    public async Task Entries_of_one_read_that_each_come_within_the_attempt_timeout_and_together_take_longer_are_saved()
    {
        var attempt = TimeSpan.FromSeconds(2);
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: attempt, time: time);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        provider.ReadingEntry = cancellationToken => ElapseAsync(time, attempt * 0.4, cancellationToken);
        var reads = provider.JournalReads.Count;
        var started = time.GetTimestamp();

        await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Equal(1, provider.JournalReads.Count - reads);
        Assert.Equal(4, provider.JournalEntriesRead);
        Assert.True(time.GetElapsedTime(started) > attempt, "The read took no longer than one attempt timeout.");
        Assert.Null(master.UnlistedSince);
        Assert.Equal(0, RowsOf(provider, deleted));
        Assert.Equal(Stored - deleted.Count, provider.Base.Count);
    }

    // The test store yields the second of the four entries of one read a tick less than the attempt timeout of the
    // checkpoint's clock after the first.
    [Fact]
    public async Task An_entry_that_comes_a_tick_within_the_attempt_timeout_after_the_one_before_is_read_and_saved()
    {
        var attempt = TimeSpan.FromSeconds(2);
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: attempt, time: time);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        provider.ReadingEntry = SecondEntryAfter(time, attempt - Tick);
        var reads = provider.JournalReads.Count;

        await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Equal(1, provider.JournalReads.Count - reads);
        Assert.Equal(4, provider.JournalEntriesRead);
        Assert.Null(master.UnlistedSince);
        Assert.Equal(0, RowsOf(provider, deleted));
        Assert.Equal(Stored - deleted.Count, provider.Base.Count);
    }

    // The test store yields the second of the four entries of one read the attempt timeout of the checkpoint's clock
    // after the first, and stops waiting for it when the read is cancelled.
    [Fact]
    public async Task An_entry_that_comes_the_attempt_timeout_after_the_one_before_cancels_the_read_and_the_checkpoint_leaves_the_base_UnlistedSince_and_the_rows_as_before()
    {
        var attempt = TimeSpan.FromSeconds(2);
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: attempt, time: time);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        var since = master.UnlistedSince;
        var based = provider.Head.BaseSequence;
        provider.ReadingEntry = SecondEntryAfter(time, attempt);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.CheckpointAsync().WaitAsync(Bound));

        Assert.Equal(1, provider.JournalEntriesRead);
        Assert.Equal(based, provider.Head.BaseSequence);
        Assert.Equal(since, master.UnlistedSince);
        Assert.Equal(deleted.Count, RowsOf(provider, deleted));
    }

    // The test store holds each save the attempt timeout of the checkpoint's clock, and stops waiting for it when the
    // save is cancelled.
    [Fact]
    public async Task A_save_held_the_attempt_timeout_is_cancelled_and_the_checkpoint_leaves_the_base_UnlistedSince_and_the_rows_as_before()
    {
        var attempt = TimeSpan.FromSeconds(2);
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, attempt: attempt, time: time);
        var deleted = await DeleteFourUnlistedAsync(master, provider);
        var since = master.UnlistedSince;
        var based = provider.Head.BaseSequence;
        var saves = provider.Saves.Count;
        provider.Saving = (_, cancellationToken) => ElapseAsync(time, attempt, cancellationToken);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.CheckpointAsync().WaitAsync(Bound));

        Assert.Equal(saves, provider.Saves.Count);
        Assert.Equal(based, provider.Head.BaseSequence);
        Assert.Equal(since, master.UnlistedSince);
        Assert.Equal(deleted.Count, RowsOf(provider, deleted));
    }

    // The test store yields the journal and then, without end, entries above its head that open as the entry of the
    // unlisted delete does, so that only their positions are wrong. Each entry arms the deadline of the read again.
    [Fact]
    public async Task A_checkpoint_whose_store_yields_entries_past_the_interval_of_a_read_fails_as_damaged_without_reading_on_and_leaves_the_base_UnlistedSince_and_the_rows_as_before()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var deleted = new List<long>(await FillThePageAsync(master, provider));
        ulong since;
        using (FillTheBudget(master))
        {
            (since, var rootIds) = await DeleteAsync(master, provider, Page + 1, Page + 1);
            deleted.AddRange(rootIds);
        }

        var through = provider.Head.Sequence;
        var based = provider.Head.BaseSequence;
        var saves = provider.Saves.Count;
        var moves = provider.Moves.Count;
        var reads = provider.JournalReads.Count;
        provider.BorrowedJournal = PastTheHead(provider, since);

        var error = await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync().WaitAsync(Bound));

        provider.BorrowedJournal = null;
        Assert.Equal(DurableRecovery.Damaged().Message, error.Message);
        Assert.Equal(1, provider.JournalReads.Count - reads);
        Assert.Equal((int)(through - since) + 2, provider.JournalEntriesRead);
        Assert.Equal(based, provider.Head.BaseSequence);
        Assert.Equal(saves, provider.Saves.Count);
        Assert.Equal(moves, provider.Moves.Count);
        Assert.Equal(since, master.UnlistedSince);
        Assert.Equal(deleted.Count, RowsOf(provider, deleted));
        Assert.Equal(Stored, provider.Base.Count);
    }

    // The room is what a checkpoint of a span of one read used at most, and one read's IDs more; the span saved with
    // it is four reads long.
    [Fact]
    public async Task A_span_of_four_reads_is_saved_with_room_for_what_a_checkpoint_of_one_read_needs_and_one_read_more()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, stored: Pieces);
        var deleted = new List<long>(await FillThePageAsync(master, provider));
        deleted.AddRange(await DeleteUnlistedAsync(master, provider, Page + 1, 2 * Page));
        Assert.Equal(1, UnsavedPages(master));
        var before = master.Drained(() => master.Budget.Charged);
        master.Budget.ResetPeak();

        await master.CheckpointAsync().WaitAsync(Bound);

        var oneRead = master.Budget.Peak - before;
        deleted.AddRange((await DeleteAsync(master, provider, (2 * Page) + 1, 3 * Page)).RootIds);
        deleted.AddRange(await DeleteUnlistedAsync(master, provider, (3 * Page) + 1, 7 * Page));
        Assert.Equal(1, UnsavedPages(master));
        master.DrainRetired();

        using (LeaveAbout(master, oneRead + MemoryBudget.ArrayBytes<long>(UnsavedChanges.PageIds), out _))
        {
            await master.CheckpointAsync().WaitAsync(Bound);
        }

        Assert.Null(master.UnlistedSince);
        Assert.Equal(0, RowsOf(provider, deleted));
        Assert.Equal(Pieces - deleted.Count, provider.Base.Count);
    }

    // Fills the page of deleted IDs by a write batch of keys 1 to Page, then deletes the keys of the reads given one
    // at a time, the first while the budget is full, so that it sets UnlistedSince. Returns that position and every
    // stored root ID deleted.
    private static async Task<(ulong Since, List<long> Deleted)> DeleteSpanAsync(EngineDatabase master,
        ControlledProvider provider, int reads)
    {
        var deleted = new List<long>(await FillThePageAsync(master, provider));
        ulong since;
        using (FillTheBudget(master))
        {
            (since, var rootIds) = await DeleteAsync(master, provider, Page + 1, Page + 1);
            deleted.AddRange(rootIds);
        }

        Assert.Equal(since, master.UnlistedSince);
        deleted.AddRange(await DeleteEachAsync(master, provider, Page + 2, Page + (reads * Page)));

        return (since, deleted);
    }

    // Fills the page of deleted IDs by a write batch of keys 1 to Page, then deletes the next four keys one at a time
    // while the budget is full, so that the next checkpoint reads them in one read. Returns every stored root ID
    // deleted.
    private static async Task<List<long>> DeleteFourUnlistedAsync(EngineDatabase master, ControlledProvider provider)
    {
        var deleted = new List<long>(await FillThePageAsync(master, provider));
        using (FillTheBudget(master))
        {
            deleted.AddRange(await DeleteEachAsync(master, provider, Page + 1, Page + 4));
        }

        Assert.NotNull(master.UnlistedSince);
        return deleted;
    }

    // Deletes the keys from first to last one at a time while the budget is full, so that none is listed: the
    // budget is filled again after every few deletes, once what they retired is freed. Returns the stored root IDs.
    private static async Task<List<long>> DeleteUnlistedAsync(EngineDatabase master, ControlledProvider provider,
        long first, long last)
    {
        const int Few = 16;
        var deleted = new List<long>();
        for (var start = first; start <= last; start += Few)
        {
            master.DrainRetired();
            using (FillTheBudget(master))
            {
                deleted.AddRange(await DeleteEachAsync(master, provider, start, Math.Min(start + Few - 1, last)));
            }
        }

        return deleted;
    }

    // The journal of the store, then copies of its entry at the position given at every position above its head,
    // without end. Each copy carries its position in its header and a digest of it, as Journal.Encode writes them,
    // so that it opens.
    private static IEnumerable<LatticeJournalEntry> PastTheHead(ControlledProvider provider, ulong position)
    {
        var journal = provider.Journal.ToList();
        foreach (var entry in journal)
        {
            yield return entry;
        }

        var template = journal.Single(entry => entry.Sequence == position);
        for (var sequence = provider.Head.Sequence + 1; ; sequence++)
        {
            var bytes = template.Effects.ToArray();

            // The position follows the magic, the version of the format and the version of the schema.
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(12), sequence);
            Journal.Digest(new ReadOnlySequence<byte>(bytes, 0, bytes.Length - SHA256.HashSizeInBytes),
                bytes.AsSpan(bytes.Length - SHA256.HashSizeInBytes));
            yield return template with { Sequence = sequence, Effects = new ReadOnlySequence<byte>(bytes) };
        }
    }

    // The test store waits the time given on the checkpoint's clock, and stops waiting when the call is cancelled
    // meanwhile, as a store does. ControlledProvider calls ReadingEntry before each entry it yields, so the time of an
    // entry counts from the engine's arming of the deadline again after the entry before.
    private static Task ElapseAsync(ControlledTime time, TimeSpan elapsed, CancellationToken cancellationToken)
    {
        time.Advance(elapsed);
        time.DeliverDueTimers();
        return cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;
    }

    // The test store yields the second entry of a read the time given after the first, and every other at once.
    private static Func<CancellationToken, Task> SecondEntryAfter(ControlledTime time, TimeSpan elapsed)
    {
        var entries = 0;
        return cancellationToken =>
        {
            entries++;
            var wait = entries == 2 ? elapsed : TimeSpan.Zero;
            return ElapseAsync(time, wait, cancellationToken);
        };
    }

    private static long[] Keys(long first, long last)
    {
        var keys = new long[last - first + 1];
        for (var index = 0; index < keys.Length; index++)
        {
            keys[index] = first + index;
        }

        return keys;
    }
}
