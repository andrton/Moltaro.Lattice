using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Memory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// A Durable master reserves the journal entry of a write when its preparation ends, and a refusal of it goes through
// the resolution of a refused write (docs/design/write-path.md, "The refusal"). Reused was inserted and deleted and
// Kept updated, so that an insert of Reused or that update needs only its estimate, and its record of outcomes, beside
// its journal entry. A read held inside the protection (HeldRead) keeps Retired after its delete, so that a refused
// write waits for it in its resolution, which the switch of a refused write tells (RefusedWriteWait). The tests
// that end with the budget at rest (HeldInventory.ExpectAtRest) store only Kept and Retired, on a counting allocator.
public sealed class JournalChargeTests
{
    private const int Mebibyte = 1024 * 1024;

    private const long Reused = 1;
    private const long Kept = 2;
    private const long Retired = 3;

    [Fact]
    public async Task An_insert_whose_journal_entry_the_budget_cannot_hold_while_a_held_read_keeps_a_retired_entity_of_6_MiB_waits_for_the_read_and_commits_once_it_has_left()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, retiredData: 6 * Mebibyte);
        using var read = await HoldRetiredAsync(master);
        using var full = LeaveAbout(master, UnitEstimate(1), out _);
        var pieces = master.Set<PieceSchema.Piece>();

        var waits = RefusedWriteWait.Begins(master);
        var insert = Task.Run(() => pieces.InsertAsync(PieceSchema.Of(Reused, 8)).AsTask());

        await RefusedWriteWait.ExpectWaitingAsync(waits, insert);
        Assert.Contains(await read.ReleaseAsync(), new long?[] { Retired, null });
        Assert.True((await insert.WaitAsync(Bound)).Changed);
        Assert.Equal(Reused, pieces.Get(Reused)?.Id);
        Assert.Equal(0, master.Counters.QueuedWrites);
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("update")]
    [InlineData("batch")]
    public async Task A_write_whose_journal_entry_the_budget_cannot_hold_after_the_resolution_is_WriteRejected_with_Limit_Memory_and_leaves_nothing_behind(string kind)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var (write, room) = Prepare(master, kind);

        await ExpectRefusedAfterTheResolutionAsync(master, provider, room, write);
    }

    [Fact]
    public async Task A_write_a_child_forwards_whose_journal_entry_the_budget_cannot_hold_after_the_resolution_is_WriteRejected_with_Limit_Memory_and_leaves_nothing_behind()
    {
        var provider = new ControlledProvider();
        await using var nodes = await ForwardingNodes.OpenAsync(store: provider);
        var master = nodes.Master;
        var pieces = master.Set<PieceSchema.Piece>();
        await nodes.StoreAsync(Reused, Kept, Retired);
        await pieces.DeleteAsync(Reused).AsTask().WaitAsync(Bound);
        master.DrainRetired();
        using var read = await HoldRetiredAsync(master);
        await nodes.Child.WaitForPositionAsync(master.Position, Bound);
        var position = master.Position;
        var journal = provider.Journal.Count;
        var charged = master.Budget.Charged;

        using (nodes.LeaveAtNextRequestFrame(UnitEstimate(1)))
        {
            var waits = RefusedWriteWait.Begins(master);
            var insert = Task.Run(() => nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Reused, 8)).AsTask());

            await RefusedWriteWait.ExpectWaitingAsync(waits, insert);
            Assert.Contains(await read.ReleaseAsync(), new long?[] { Retired, null });
            await RefusedAsync(insert, LatticeLimitEnum.Memory);
        }

        Assert.Null(pieces.Get(Reused));
        Assert.Equal(position, master.Position);
        Assert.Equal(journal, provider.Journal.Count);
        Assert.Equal(0, master.Counters.QueuedWrites);
        await Settled.WaitAsync(master, nodes.Child);
        Assert.True(master.Budget.Charged <= charged, "The refused write left a charge in the budget.");
    }

    [Fact]
    public async Task An_insert_with_room_for_its_estimate_and_the_journal_charge_of_its_entry_derived_from_the_layout_commits_without_waiting()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        using var read = await HoldRetiredAsync(master);
        var pieces = master.Set<PieceSchema.Piece>();

        using (LeaveAbout(master, UnitEstimate(1) + InsertJournalCharge(provider), out _))
        {
            var waits = RefusedWriteWait.Begins(master);
            var inserted = await pieces.InsertAsync(PieceSchema.Of(Reused, 8)).AsTask().WaitAsync(Bound);

            Assert.False(waits.IsCompleted, "The insert waited for the held read.");
            Assert.True(inserted.Changed);
        }

        Assert.Equal(Reused, pieces.Get(Reused)?.Id);
        Assert.Contains(await read.ReleaseAsync(), new long?[] { Retired, null });
    }

    [Fact]
    public async Task An_insert_with_8_bytes_less_than_its_estimate_and_the_journal_charge_of_its_entry_is_refused_after_the_resolution_and_leaves_nothing_behind()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var room = UnitEstimate(1) + InsertJournalCharge(provider) - 8;

        await ExpectRefusedAfterTheResolutionAsync(master, provider, room,
            () => master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Reused, 8)).AsTask());
    }

    [Theory]
    [InlineData("committed")]
    [InlineData("refused")]
    [InlineData("cancelled")]
    [InlineData("failed")]
    public async Task The_charge_is_what_it_was_before_after_an_insert_that_committed_was_refused_was_cancelled_before_its_group_was_handed_over_or_whose_group_failed_definitely(string outcome)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var pieces = master.Set<PieceSchema.Piece>();
        var charged = master.Budget.Charged;

        switch (outcome)
        {
            case "committed":
                Assert.True((await pieces.InsertAsync(PieceSchema.Of(Reused, 8)).AsTask().WaitAsync(Bound)).Changed);
                break;
            case "refused":
                using (LeaveAbout(master, UnitEstimate(1), out _))
                {
                    await RefusedAsync(pieces.InsertAsync(PieceSchema.Of(Reused, 8)).AsTask(), LatticeLimitEnum.Memory);
                }

                break;
            case "cancelled":
                await CancelBehindAHeldCommitAsync(master, provider);
                break;
            default:
                provider.Committing = _ => Task.FromException(new LatticeException(LatticeErrorEnum.Unavailable, "The store rolled the commit back."));
                var failure = await Assert.ThrowsAsync<LatticeException>(() => pieces.InsertAsync(PieceSchema.Of(Reused, 8)).AsTask().WaitAsync(Bound));
                Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
                provider.Committing = null;
                break;
        }

        Assert.Equal(charged, master.Drained(() => master.Budget.Charged));
    }

    // A write batch over two entity types, with an insert of a piece whose entry needs two pieces, an insert of a
    // holder and a delete, waits in its resolution for a held read; with room for all it needs but its journal entry
    // it is then refused and leaves nothing behind; with room for that entry too it commits without waiting.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_batch_over_two_types_refused_for_its_journal_entry_after_the_resolution_leaves_nothing_and_with_room_for_it_commits(bool room)
    {
        const int Room = 32 * 1024;
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        await using var master = await DurableMaster.OpenWithFourSegmentsAsync(provider, PieceSchema.Schema, allocator);
        var pieces = master.Set<PieceSchema.Piece>();
        var holders = master.Set("Holder");
        await StoreKeptAndRetiredAsync(master);
        var position = master.Position;
        var journal = provider.Journal.Count;
        var receipts = provider.Receipts.Count;

        using (var batch = master.CreateWriteBatch())
        {
            batch.Insert(PieceSchema.Patterned(1, 100_000));
            batch.Insert(new LatticeRecord(holders.EntityType) { ["Id"] = 1L, ["Lines"] = new Dictionary<string, string> { ["a"] = "line" } });
            batch.Delete("Piece", Kept);
            using var read = await HoldRetiredAsync(master);
            using (LeaveAbout(master, room ? Room + (4L * TransferBuffer.PieceSize) : Room, out _))
            {
                var charged = master.Budget.Charged;
                var waits = RefusedWriteWait.Begins(master);
                var commit = Task.Run(() => batch.CommitAsync().AsTask());
                if (room)
                {
                    Assert.True((await commit.WaitAsync(Bound)).Changed);
                    Assert.False(waits.IsCompleted, "The batch waited for the held read.");
                }
                else
                {
                    await RefusedWriteWait.ExpectWaitingAsync(waits, commit);
                    await read.ReleaseAsync();
                    await RefusedAsync(commit, LatticeLimitEnum.Memory);
                    Assert.True(master.Budget.Charged <= charged, "The refused batch left a charge in the budget.");
                }
            }

            await read.ReleaseAsync();
        }

        if (room)
        {
            Assert.Null(pieces.Get(Kept));
            Assert.Equal(100_000, pieces.Get(1L)?.Data?.Length);
        }
        else
        {
            Assert.Equal(8, pieces.Get(Kept)?.Name.Length);
            Assert.Null(pieces.Get(1L));
            Assert.Null(holders.Get(1L));
            Assert.Equal(position.Sequence + 1, master.Position.Sequence);
            Assert.Equal(journal + 1, provider.Journal.Count);
            Assert.Equal(receipts + 1, provider.Receipts.Count);
            Assert.Null(master.UnlistedSince);
        }

        Assert.Equal(0, master.Counters.QueuedWrites);
        master.Drained(() => ExpectAtRest(master, allocator));
    }

    // Writes racing at the edge of the budget, each with an entry of two pieces: each one either commits, with its
    // entry in the journal, or is refused for memory and absent; none spends a reservation twice, so at rest the
    // charge is the inventory.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task Inserts_racing_at_the_edge_of_the_budget_commit_or_are_refused_whole_and_leave_the_budget_at_rest(int entries)
    {
        const int Writers = 12;
        const int Data = 70_000;
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        await using var master = await DurableMaster.OpenWithFourSegmentsAsync(provider, PieceSchema.Schema, allocator);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Patterned(100, Data)).AsTask().WaitAsync(Bound);
        var charge = JournalCharge(provider.EffectsAt(master.Position.Sequence).Length);
        var journal = provider.Journal.Count;

        var outcomes = new Task<LatticeWriteResult>[Writers];
        using (LeaveAbout(master, (32 * 1024) + (entries * charge), out _))
        {
            using var start = new ManualResetEventSlim();
            for (var index = 0; index < Writers; index++)
            {
                var key = index + 1L;
                outcomes[index] = Task.Run(() =>
                {
                    start.Wait(Bound);
                    return pieces.InsertAsync(PieceSchema.Patterned(key, Data)).AsTask();
                });
            }

            start.Set();
            await Task.WhenAll(outcomes.Select(outcome => outcome.ContinueWith(_ => { }, TaskScheduler.Default))).WaitAsync(Bound);
        }

        var committed = 0;
        for (var index = 0; index < Writers; index++)
        {
            if (outcomes[index].IsCompletedSuccessfully)
            {
                committed++;
                Assert.Equal(Data, pieces.Get(index + 1L)?.Data?.Length);
            }
            else
            {
                await RefusedAsync(outcomes[index], LatticeLimitEnum.Memory);
                Assert.Null(pieces.Get(index + 1L));
            }
        }

        // With room for one entry the last try of each resolution, made with no other write prepared, succeeds.
        Assert.Equal(entries == 0 ? 0 : Writers, committed);
        Assert.Equal(journal + committed, provider.Journal.Count);
        Assert.Equal(0, master.Counters.QueuedWrites);
        master.Drained(() => ExpectAtRest(master, allocator));
    }

    // While the commit of a delete is held, inserts with entries of two pieces are prepared until the budget holds no
    // more journal entries; the others are refused at their preparation and wait in their resolution. Once the commit
    // is released, the prepared writes commit as a group and each waiting one commits after them.
    [Fact]
    public async Task A_group_whose_later_writes_were_refused_at_their_preparation_commits_the_prepared_ones_and_the_others_commit_after_it()
    {
        const int Writers = 6;
        const int Data = 70_000;
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        await using var master = await DurableMaster.OpenWithFourSegmentsAsync(provider, PieceSchema.Schema, allocator);
        var pieces = master.Set<PieceSchema.Piece>();
        await StoreKeptAndRetiredAsync(master);
        await pieces.InsertAsync(PieceSchema.Patterned(100, Data)).AsTask().WaitAsync(Bound);
        var charge = JournalCharge(provider.EffectsAt(master.Position.Sequence).Length);
        var journal = provider.Journal.Count;

        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var delete = pieces.DeleteAsync(Kept).AsTask();
        await held.ReachedAsync(delete);
        provider.Committing = null;

        var inserts = new Task<LatticeWriteResult>[Writers];
        using (LeaveAbout(master, (32 * 1024) + (2 * charge), out _))
        {
            var waits = RefusedWriteWait.Begins(master);
            for (var index = 0; index < Writers; index++)
            {
                var key = index + 10L;
                inserts[index] = Task.Run(() => pieces.InsertAsync(PieceSchema.Patterned(key, Data)).AsTask());
            }

            await Eventually.HoldsAsync(() => master.Counters.QueuedWrites >= Writers + 1, "The inserts were not admitted.");
            await waits.WaitAsync(Bound);

            // The budget stays held: each refused insert commits once the group before it gave its entries back.
            held.Release();
            Assert.True((await delete.WaitAsync(Bound)).Changed);
            foreach (var insert in inserts)
            {
                Assert.True((await insert.WaitAsync(Bound)).Changed);
            }
        }

        Assert.Equal(journal + 1 + Writers, provider.Journal.Count);
        master.Drained(() => ExpectAtRest(master, allocator));
    }

    // A group of inserts with entries of several pieces, prepared behind a held commit, whose own commit fails
    // definitely: each insert fails, every entry is given back once, and a later insert commits.
    [Fact]
    public async Task A_group_of_entries_of_several_pieces_whose_commit_fails_definitely_gives_every_charge_back_once()
    {
        const int Writers = 4;
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        await using var master = await DurableMaster.OpenWithFourSegmentsAsync(provider, PieceSchema.Schema, allocator);
        var pieces = master.Set<PieceSchema.Piece>();
        await StoreKeptAndRetiredAsync(master);
        var journal = provider.Journal.Count;

        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var delete = pieces.DeleteAsync(Kept).AsTask();
        await held.ReachedAsync(delete);
        provider.Committing = _ => Task.FromException(new LatticeException(LatticeErrorEnum.Unavailable, "The store rolled the commit back."));

        var inserts = new Task<LatticeWriteResult>[Writers];
        for (var index = 0; index < Writers; index++)
        {
            inserts[index] = pieces.InsertAsync(PieceSchema.Patterned(index + 10L, 150_000 + index)).AsTask();
        }

        Assert.Equal(Writers + 1, master.Counters.QueuedWrites);
        held.Release();
        Assert.True((await delete.WaitAsync(Bound)).Changed);
        foreach (var insert in inserts)
        {
            Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => insert.WaitAsync(Bound))).Error);
        }

        provider.Committing = null;
        Assert.Equal(journal + 1, provider.Journal.Count);
        master.Drained(() => ExpectAtRest(master, allocator));

        Assert.True((await pieces.InsertAsync(PieceSchema.Patterned(20, 150_000)).AsTask().WaitAsync(Bound)).Changed);
        master.Drained(() => ExpectAtRest(master, allocator));
    }

    // An insert cancelled while it waits in its resolution ends cancelled and leaves nothing behind.
    [Fact]
    public async Task An_insert_cancelled_while_it_waits_in_its_resolution_for_its_journal_entry_leaves_nothing_and_the_budget_at_rest()
    {
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        await using var master = await DurableMaster.OpenWithFourSegmentsAsync(provider, PieceSchema.Schema, allocator);
        var pieces = master.Set<PieceSchema.Piece>();
        await StoreKeptAndRetiredAsync(master);
        using (var read = await HoldRetiredAsync(master))
        {
            var position = master.Position;
            var journal = provider.Journal.Count;
            var receipts = provider.Receipts.Count;
            using (LeaveAbout(master, 32 * 1024, out _))
            {
                using var cancellation = new CancellationTokenSource();
                var waits = RefusedWriteWait.Begins(master);
                var insert = Task.Run(() => pieces.InsertAsync(PieceSchema.Patterned(1, 100_000), cancellation.Token).AsTask());

                await RefusedWriteWait.ExpectWaitingAsync(waits, insert);
                await cancellation.CancelAsync();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => insert.WaitAsync(Bound));
            }

            await read.ReleaseAsync();
            Assert.Null(pieces.Get(1L));
            Assert.Equal(position, master.Position);
            Assert.Equal(journal, provider.Journal.Count);
            Assert.Equal(receipts, provider.Receipts.Count);
        }

        Assert.Equal(0, master.Counters.QueuedWrites);
        master.Drained(() => ExpectAtRest(master, allocator));
    }

    // Reused is inserted and deleted, first of all, so that its insert is the entry at position 1; Kept is stored
    // and updated once, and Retired stored with the data given. What these writes retired is freed.
    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider, int? retiredData = null)
    {
        var master = DurableMaster.WithFourSegments(provider, PieceSchema.Schema);
        try
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            var pieces = master.Set<PieceSchema.Piece>();
            Assert.Equal(1UL, (await pieces.InsertAsync(PieceSchema.Of(Reused, 8)).AsTask().WaitAsync(Bound)).Position.Sequence);
            await pieces.DeleteAsync(Reused).AsTask().WaitAsync(Bound);
            await pieces.InsertAsync(PieceSchema.Of(Kept, 8)).AsTask().WaitAsync(Bound);
            await pieces.InsertAsync(PieceSchema.Of(Retired, 8, data: retiredData)).AsTask().WaitAsync(Bound);
            var update = pieces.CreateUpdate(Kept);
            update.Assign("Name", "warming");
            await update.CommitAsync().AsTask().WaitAsync(Bound);
            master.DrainRetired();
            return master;
        }
        catch
        {
            await master.DisposeAsync();
            throw;
        }
    }

    // Holds a read of Retired inside the protection and deletes Retired under it: the read keeps the retired
    // entity until the test lets it go.
    private static async Task<HeldRead> HoldRetiredAsync(EngineDatabase master)
    {
        var pieces = master.Set<PieceSchema.Piece>();
        var read = await HeldRead.StartAsync(master, () => pieces.Get(Retired)?.Id);
        try
        {
            Assert.True((await pieces.DeleteAsync(Retired).AsTask().WaitAsync(Bound)).Changed);
            return read;
        }
        catch
        {
            read.Dispose();
            throw;
        }
    }

    // The write of the kind and what it needs but its journal entry. An insert and a write batch add Reused; the
    // update changes the Name of Kept. The batch is made now, and its builder charges its member now.
    private static (Func<Task> Write, long Room) Prepare(EngineDatabase master, string kind)
    {
        var pieces = master.Set<PieceSchema.Piece>();
        switch (kind)
        {
            case "insert":
                return (() => pieces.InsertAsync(PieceSchema.Of(Reused, 8)).AsTask(), UnitEstimate(1));
            case "update":
                var update = pieces.CreateUpdate(Kept);
                update.Assign("Name", "updated");
                var record = RuntimeLayout.ArrayBytes(typeof(byte), UpdateOutcome.BitmapLength(1));
                return (() => update.CommitAsync().AsTask(), BatchInputCharge.PerUnitBytes + UpdateEstimate(master, update) + record);
            default:
                var batch = master.CreateWriteBatch();
                batch.Insert(PieceSchema.Of(Reused, 8));
                return (() => batch.CommitAsync().AsTask(), 0);
        }
    }

    // With the room given and Retired kept by a held read, the write waits in its resolution, and once the read
    // has left it is WriteRejected with Limit Memory: Reused is absent, Kept unchanged, the position and the
    // journal of the provider are as they were, no write is queued and the charge is not above what it was.
    private static async Task ExpectRefusedAfterTheResolutionAsync(EngineDatabase master, ControlledProvider provider,
        long room, Func<Task> write)
    {
        var pieces = master.Set<PieceSchema.Piece>();
        using var read = await HoldRetiredAsync(master);
        var position = master.Position;
        var journal = provider.Journal.Count;
        using (LeaveAbout(master, room, out _))
        {
            var charged = master.Budget.Charged;
            var waits = RefusedWriteWait.Begins(master);
            var refused = Task.Run(write);

            await RefusedWriteWait.ExpectWaitingAsync(waits, refused);
            Assert.Contains(await read.ReleaseAsync(), new long?[] { Retired, null });
            await RefusedAsync(refused, LatticeLimitEnum.Memory);
            Assert.True(master.Budget.Charged <= charged, "The refused write left a charge in the budget.");
        }

        Assert.Null(pieces.Get(Reused));
        Assert.Equal("warming", pieces.Get(Kept)?.Name);
        Assert.Equal(position, master.Position);
        Assert.Equal(journal, provider.Journal.Count);
        Assert.Equal(0, master.Counters.QueuedWrites);
    }

    // What the buffer of the journal entry of an insert of Reused charges, from the layout of the entry: a header of
    // 72 bytes; the envelope of its one effect, 25 bytes of its kind, type, member, lifetime number and last
    // mutation; the length of the image, 8 bytes, and the image; and a SHA-256 digest of 32 bytes. The image is
    // that of the insert of Reused at position 1, the same entity.
    private static long InsertJournalCharge(ControlledProvider provider)
    {
        var entry = provider.EffectsAt(1).ToArray();
        var image = BinaryPrimitives.ReadInt64LittleEndian(entry.AsSpan(72 + 25, 8));
        var length = 72 + 25 + 8 + image + 32;
        Assert.Equal(entry.Length, length);
        return RuntimeLayout.ArrayBytes(typeof(byte), checked((int)length));
    }

    // What the pieces of an entry of the length charge: the first what full pieces leave over, every later one a
    // full piece (docs/design/write-path.md, "The refusal").
    private static long JournalCharge(long length)
    {
        var later = (length - 1) / TransferBuffer.PieceSize;
        return RuntimeLayout.ArrayBytes(typeof(byte), checked((int)(length - (later * TransferBuffer.PieceSize)))) +
            (later * RuntimeLayout.ArrayBytes(typeof(byte), TransferBuffer.PieceSize));
    }

    // Kept and Retired alone, on a master opened with nothing stored; what the writes retired is freed.
    private static async Task StoreKeptAndRetiredAsync(EngineDatabase master)
    {
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(Kept, 8)).AsTask().WaitAsync(Bound);
        await pieces.InsertAsync(PieceSchema.Of(Retired, 8)).AsTask().WaitAsync(Bound);
        master.DrainRetired();
    }

    // An insert of Reused prepared while the commit of a delete is held, so that it waits for the next group, and
    // cancelled there: it ends in OperationCanceledException and the delete commits once released.
    private static async Task CancelBehindAHeldCommitAsync(EngineDatabase master, ControlledProvider provider)
    {
        var pieces = master.Set<PieceSchema.Piece>();
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var delete = pieces.DeleteAsync(Kept).AsTask();
        await held.ReachedAsync(delete);
        provider.Committing = null;
        var during = master.Budget.Charged;

        using var cancellation = new CancellationTokenSource();
        var insert = pieces.InsertAsync(PieceSchema.Of(Reused, 8), cancellation.Token).AsTask();
        Assert.True(master.Budget.Charged >= during + UnitEstimate(1), "The insert was not admitted.");
        await cancellation.CancelAsync();
        held.Release();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => insert.WaitAsync(Bound));
        Assert.True((await delete.WaitAsync(Bound)).Changed);
        Assert.Null(pieces.Get(Reused));
    }
}
