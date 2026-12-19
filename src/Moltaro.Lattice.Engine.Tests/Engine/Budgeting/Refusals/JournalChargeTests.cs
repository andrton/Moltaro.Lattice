using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Memory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// A Durable master reserves the journal entry of a write when its preparation ends, and a refusal of it goes through
// the resolution of a refused write (docs/design/write-path.md, "The refusal"). Reused was inserted and deleted and
// Kept updated, so that an insert of Reused or that update needs only its estimate, and its record of outcomes, beside
// its journal entry. A read held inside the protection (HeldRead) keeps Retired after its delete, so that a refused
// write waits for it in its resolution, which the switch of a refused write tells (RefusedWriteWait).
public sealed class JournalChargeTests
{
    private const int Mebibyte = 1024 * 1024;

    private const long Reused = 1;
    private const long Kept = 2;
    private const long Retired = 3;

    [Fact(Skip = NotBuiltYet.Reason)]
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

    [Theory(Skip = NotBuiltYet.Reason)]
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

    [Fact(Skip = NotBuiltYet.Reason)]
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
        Assert.True(master.Budget.Charged <= charged, "The refused write left a charge in the budget.");
    }

    [Fact(Skip = NotBuiltYet.Reason)]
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

    [Fact(Skip = NotBuiltYet.Reason)]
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

        master.DrainRetired();
        Assert.Equal(charged, master.Budget.Charged);
    }

    // A Durable master of four segments and one MiB whose arena keeps no empty segment. Reused is inserted and
    // deleted, first of all, so that its insert is the entry at position 1; Kept is stored and updated once, and
    // Retired stored with the data given. What these writes retired is freed.
    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider, int? retiredData = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
        }, new EngineTestInputs
        {
            Arena = new ArenaOptions { MemoryLimit = (4L * Segment) + Mebibyte, ReservedSegments = 0 },
            Allocator = new NativeAllocator(),
            DisableBackgroundMaintenance = true,
        });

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
    // 64 bytes; the envelope of its one effect, 25 bytes of its kind, type, member, stored root ID and last
    // mutation; the length of the image, 8 bytes, and the image; and a SHA-256 digest of 32 bytes. The image is
    // that of the insert of Reused at position 1, the same entity.
    private static long InsertJournalCharge(ControlledProvider provider)
    {
        var entry = provider.Journal.Single(entry => entry.Sequence == 1).Effects.ToArray();
        var image = BinaryPrimitives.ReadInt64LittleEndian(entry.AsSpan(64 + 25, 8));
        var length = 64 + 25 + 8 + image + 32;
        Assert.Equal(entry.Length, length);
        return RuntimeLayout.ArrayBytes(typeof(byte), checked((int)length));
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
