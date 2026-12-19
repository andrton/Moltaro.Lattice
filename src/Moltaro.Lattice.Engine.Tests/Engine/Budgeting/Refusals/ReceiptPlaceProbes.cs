using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Operations;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.RefusedWriteWait;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Refusals;

// Probes of a fresh write on a MemoryOnly master whose result needs a page of the table of operation results that
// the budget refuses: it waits for its place, part of the waiting write, and takes it at its first try
// (docs/design/write-path.md, "The refusal"; docs/design/operation-retry-protocol.md, "MemoryOnly" and "Repeat and
// status behavior"). Each probe fills the first page as ReceiptTableGrowthTests does and holds the budget full:
// - a repeat under the ID of a write that waits for its place joins it before its first try, during its
//   resolution and after it took its place, and the write is executed once; an ID used for another request is
//   OperationConflict;
// - a write that ends without its place, refused, withdrawn by its token or ended by the close, leaves no receipt,
//   no page and no charge; its ID is Unknown, and a later repeat executes it once as a new first admission;
// - two writes waiting for their places at once keep their own receipts when the first ends.
// Every wait is bounded.
public sealed class ReceiptPlaceProbes
{
    private const int Mebibyte = 1024 * 1024;

    // The writes the first page holds before a write that is not a delete needs the second.
    private const int FirstPage = 127;

    // The key of the deletes that fill the first page; no write of the probes stores it.
    private const long Absent = 99;

    [Fact]
    public async Task Repeats_before_the_first_try_during_the_resolution_and_after_the_place_is_taken_join_the_one_execution()
    {
        var storage = new HeldPersistence(holding: false);
        var captured = new List<LatticeOperationId>();
        await using var database = await OperationMaster.OpenAsync(new ControlledTime(), captured.Add, storage);
        var pieces = database.Set<PieceSchema.Piece>();

        try
        {
            var (updating, heldUpdate, full) = await HoldAnUpdateInFlightAsync(database, storage);
            using var budget = full;

            var waits = Begins(database);
            var first = Task.Run(() => pieces.InsertAsync(PieceSchema.Of(2, name: 10)).AsTask());
            await ExpectWaitingAsync(waits, first);
            var firstId = captured[^1];

            // Admitted behind the first, the second waits for its place before its first try.
            var second = pieces.InsertAsync(PieceSchema.Of(3, name: 10)).AsTask();
            var secondId = captured[^1];
            Assert.NotEqual(firstId, secondId);
            Assert.False(second.IsCompleted, $"The second write ended before the first: {Outcome(second)}.");

            var beforeFirstTry = pieces.InsertAsync(PieceSchema.Of(3, name: 10), secondId).AsTask();
            var duringResolution = pieces.InsertAsync(PieceSchema.Of(2, name: 10), firstId).AsTask();
            var conflict = await Assert.ThrowsAsync<LatticeException>(() =>
                pieces.InsertAsync(PieceSchema.Of(4, name: 10), firstId).AsTask().WaitAsync(Bound));

            Assert.Equal(LatticeErrorEnum.OperationConflict, conflict.Error);
            Assert.False(beforeFirstTry.IsCompleted, $"The repeat before the first try ended: {Outcome(beforeFirstTry)}.");
            Assert.False(duringResolution.IsCompleted, $"The repeat during the resolution ended: {Outcome(duringResolution)}.");
            Assert.Equal(LatticeOperationStateEnum.Pending, (await database.GetOperationStatusAsync(firstId)).State);
            Assert.Equal(LatticeOperationStateEnum.Pending, (await database.GetOperationStatusAsync(secondId)).State);
            Assert.Equal(3, database.Counters.QueuedWrites);
            Assert.Equal(1, ReceiptPages(database));

            // The update completes; the first write takes its place and is held in the persistence step.
            heldUpdate.Release();
            var updated = await updating.WaitAsync(Bound);
            var heldFirst = await storage.NextAsync();

            var afterPlace = pieces.InsertAsync(PieceSchema.Of(2, name: 10), firstId).AsTask();
            Assert.False(afterPlace.IsCompleted, $"The repeat after the place was taken ended: {Outcome(afterPlace)}.");
            Assert.Equal(2, ReceiptPages(database));

            storage.ReleaseAll();
            heldFirst.Release();

            var firstWritten = await first.WaitAsync(Bound);
            var secondWritten = await second.WaitAsync(Bound);

            Assert.Equal(firstWritten, await duringResolution.WaitAsync(Bound));
            Assert.Equal(firstWritten, await afterPlace.WaitAsync(Bound));
            Assert.Equal(secondWritten, await beforeFirstTry.WaitAsync(Bound));
            Assert.Equal(firstId, firstWritten.OperationId);
            Assert.Equal(secondId, secondWritten.OperationId);

            // Each executed once: two positions after the update, and a repeat after the end executes nothing.
            Assert.Equal(updated.Position.Sequence + 2, database.Position.Sequence);
            Assert.Equal(firstWritten, await pieces.InsertAsync(PieceSchema.Of(2, name: 10), firstId).AsTask().WaitAsync(Bound));
            Assert.Equal(secondWritten, await pieces.InsertAsync(PieceSchema.Of(3, name: 10), secondId).AsTask().WaitAsync(Bound));
            Assert.Equal(updated.Position.Sequence + 2, database.Position.Sequence);
            Assert.Equal(LatticeOperationStateEnum.Committed, (await database.GetOperationStatusAsync(firstId)).State);
            Assert.Equal(0, database.Counters.QueuedWrites);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    // The rule applied: no visible receipt is Unknown, and a repeat executes the write once as a new first
    // admission while the retention window of its generation lasts (docs/design/operation-retry-protocol.md).
    [Fact]
    public async Task Repeat_after_the_write_was_refused_without_its_place_finds_no_receipt_and_executes_the_write_once_as_a_new_admission()
    {
        var captured = new List<LatticeOperationId>();
        await using var database = await OperationMaster.OpenAsync(new ControlledTime(), captured.Add);
        var pieces = database.Set<PieceSchema.Piece>();
        var (read, full) = await HoldARefusingReadAsync(database);
        var charged = database.InspectHeld().Charged;
        var position = database.Position;

        var waits = Begins(database);
        var write = Task.Run(() => pieces.InsertAsync(PieceSchema.Of(3, name: 10)).AsTask());
        await ExpectWaitingAsync(waits, write);
        var id = captured[^1];
        var joined = pieces.InsertAsync(PieceSchema.Of(3, name: 10), id).AsTask();

        Assert.False(joined.IsCompleted, $"The repeat ended while the write waited: {Outcome(joined)}.");
        await read.ReleaseAsync();
        read.Dispose();

        var refusal = await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(Bound));
        var joinedRefusal = await Assert.ThrowsAsync<LatticeException>(() => joined.WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.WriteRejected, refusal.Error);
        Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
        Assert.Equal(id, refusal.OperationId);
        Assert.Equal(LatticeErrorEnum.WriteRejected, joinedRefusal.Error);
        await ExpectNothingLeftAsync(database, id, charged, position);

        full.Dispose();
        var repeated = await pieces.InsertAsync(PieceSchema.Of(3, name: 10), id).AsTask().WaitAsync(Bound);

        Assert.True(repeated.Changed);
        Assert.Equal(id, repeated.OperationId);
        Assert.Equal(position.Sequence + 1, repeated.Position.Sequence);
        Assert.Equal(repeated, await pieces.InsertAsync(PieceSchema.Of(3, name: 10), id).AsTask().WaitAsync(Bound));
        Assert.Equal(repeated.Position, database.Position);
        Assert.Equal(LatticeOperationStateEnum.Committed, (await database.GetOperationStatusAsync(id)).State);
    }

    // An update, so that the record of the outcomes of its commands, made only once it has its place, is probed too.
    [Fact]
    public async Task Update_withdrawn_by_its_token_while_it_waits_for_its_place_leaves_no_receipt_no_page_and_no_charge()
    {
        var captured = new List<LatticeOperationId>();
        await using var database = await OperationMaster.OpenAsync(new ControlledTime(), captured.Add);
        var (read, full) = await HoldARefusingReadAsync(database);
        using var budget = full;
        using var held = read;
        using var cancel = new CancellationTokenSource();
        var charged = database.InspectHeld().Charged;
        var position = database.Position;

        var waits = Begins(database);
        var update = database.Set("Piece").CreateUpdate(1L);
        update.Assign("Name", new string('u', 20));
        var write = Task.Run(() => update.CommitAsync(cancel.Token).AsTask());
        await ExpectWaitingAsync(waits, write);
        var id = captured[^1];
        var joined = database.Set("Piece").CreateUpdate(1L);
        joined.Assign("Name", new string('u', 20));
        var repeat = joined.CommitAsync(id).AsTask();

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Bound));
        var withdrawn = await Assert.ThrowsAsync<LatticeException>(() => repeat.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, withdrawn.Error);

        await read.ReleaseAsync();
        await ExpectNothingLeftAsync(database, id, charged, position);
        Assert.Equal(10, database.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
    }

    [Fact]
    public async Task Two_writes_waiting_for_their_places_keep_their_own_receipts_when_the_first_is_withdrawn()
    {
        var storage = new HeldPersistence(holding: false);
        var captured = new List<LatticeOperationId>();
        await using var database = await OperationMaster.OpenAsync(new ControlledTime(), captured.Add, storage);
        var pieces = database.Set<PieceSchema.Piece>();

        try
        {
            var (updating, heldUpdate, full) = await HoldAnUpdateInFlightAsync(database, storage);
            using var budget = full;
            using var cancel = new CancellationTokenSource();

            var waits = Begins(database);
            var first = Task.Run(() => pieces.InsertAsync(PieceSchema.Of(2, name: 10), cancel.Token).AsTask());
            await ExpectWaitingAsync(waits, first);
            var firstId = captured[^1];
            var second = pieces.InsertAsync(PieceSchema.Of(3, name: 10)).AsTask();
            var secondId = captured[^1];
            var joinedFirst = pieces.InsertAsync(PieceSchema.Of(2, name: 10), firstId).AsTask();

            // The first leaves the list of the receipts waiting for a place, and the second moves to its index.
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Bound));
            var withdrawn = await Assert.ThrowsAsync<LatticeException>(() => joinedFirst.WaitAsync(Bound));

            Assert.Equal(LatticeErrorEnum.Unavailable, withdrawn.Error);
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await database.GetOperationStatusAsync(firstId)).State);
            Assert.Equal(LatticeOperationStateEnum.Pending, (await database.GetOperationStatusAsync(secondId)).State);

            var joinedSecond = pieces.InsertAsync(PieceSchema.Of(3, name: 10), secondId).AsTask();
            var conflict = await Assert.ThrowsAsync<LatticeException>(() =>
                pieces.InsertAsync(PieceSchema.Of(2, name: 10), secondId).AsTask().WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.OperationConflict, conflict.Error);
            Assert.False(joinedSecond.IsCompleted, $"The repeat of the second write ended: {Outcome(joinedSecond)}.");

            // The withdrawn write repeated: a new first admission, which waits for its place behind the second.
            var repeatedFirst = pieces.InsertAsync(PieceSchema.Of(2, name: 10), firstId).AsTask();
            Assert.False(repeatedFirst.IsCompleted, $"The repeat of the withdrawn write ended: {Outcome(repeatedFirst)}.");
            Assert.Equal(LatticeOperationStateEnum.Pending, (await database.GetOperationStatusAsync(firstId)).State);
            Assert.Equal(3, database.Counters.QueuedWrites);

            storage.ReleaseAll();
            heldUpdate.Release();

            var updated = await updating.WaitAsync(Bound);
            var secondWritten = await second.WaitAsync(Bound);
            var firstWritten = await repeatedFirst.WaitAsync(Bound);

            Assert.Equal(secondWritten, await joinedSecond.WaitAsync(Bound));
            Assert.Equal(secondId, secondWritten.OperationId);
            Assert.Equal(firstId, firstWritten.OperationId);
            Assert.True(firstWritten.Changed);
            Assert.True(secondWritten.Changed);
            Assert.Equal(updated.Position.Sequence + 2, database.Position.Sequence);
            Assert.Equal(10, pieces.Get(2L)?.Name.Length);
            Assert.Equal(10, pieces.Get(3L)?.Name.Length);
            Assert.Equal(0, database.Counters.QueuedWrites);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    [Fact]
    public async Task Close_while_two_writes_wait_for_their_places_ends_both_and_completes_within_the_bound()
    {
        var captured = new List<LatticeOperationId>();
        await using var database = await OperationMaster.OpenAsync(new ControlledTime(), captured.Add);
        var pieces = database.Set<PieceSchema.Piece>();
        var (read, full) = await HoldARefusingReadAsync(database);
        using var budget = full;
        using var held = read;

        var waits = Begins(database);
        var first = Task.Run(() => pieces.InsertAsync(PieceSchema.Of(3, name: 10)).AsTask());
        await ExpectWaitingAsync(waits, first);
        var second = pieces.InsertAsync(PieceSchema.Of(4, name: 10)).AsTask();
        var secondId = captured[^1];
        var joinedSecond = pieces.InsertAsync(PieceSchema.Of(4, name: 10), secondId).AsTask();
        Assert.False(second.IsCompleted, $"The second write ended before the first: {Outcome(second)}.");

        var closing = Task.Run(() => database.CloseAsync().AsTask());
        await read.ReleaseAsync();

        await closing.WaitAsync(Bound);
        await ExpectEndedForCloseAsync(first);
        await ExpectEndedForCloseAsync(second);
        await ExpectEndedForCloseAsync(joinedSecond);
    }

    // The update of entity 1 that the persistence step holds with an estimate of 1 MiB in the budget, the first page
    // full but for its last place, and the charged array that leaves no room in the budget.
    private static async Task<(Task<LatticeWriteResult> Updating, HeldCommit Held, IDisposable Full)> HoldAnUpdateInFlightAsync(
        EngineDatabase database, HeldPersistence storage)
    {
        var pieces = database.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, name: 10));
        await FillTheFirstPageAsync(database, made: 1);
        storage.Hold();

        var update = database.Set("Piece").CreateUpdate(1L);
        update.Assign("Data", new byte[Mebibyte]);
        var updating = update.CommitAsync().AsTask();
        var held = await storage.NextAsync();
        Assert.Equal(1, ReceiptPages(database));

        return (updating, held, LeaveAbout(database, 0, out _));
    }

    // A read held inside the protection that keeps entity 2, deleted by the 127th write, which frees no room for a
    // page; and the charged array that leaves no room in the budget. Entity 1 stays stored. The read tolerates the close.
    private static async Task<(HeldRead Read, IDisposable Full)> HoldARefusingReadAsync(EngineDatabase database)
    {
        var pieces = database.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, name: 10));
        await pieces.InsertAsync(PieceSchema.Of(2, name: 10));
        await FillTheFirstPageAsync(database, made: 2);

        var read = await HeldRead.StartAsync(database, () =>
        {
            try
            {
                return pieces.Get(2L)?.Name.Length;
            }
            catch (ObjectDisposedException)
            {
                return -1;
            }
        });
        Assert.True((await pieces.DeleteAsync(2L).AsTask().WaitAsync(Bound)).Changed);
        Assert.Equal(1, ReceiptPages(database));

        return (read, LeaveAbout(database, 0, out _));
    }

    // Deletes of an absent key until the first page holds the results of 126 writes.
    private static async Task FillTheFirstPageAsync(EngineDatabase database, int made)
    {
        var pieces = database.Set<PieceSchema.Piece>();

        for (var results = made; results < FirstPage - 1; results++)
        {
            Assert.False((await pieces.DeleteAsync(Absent).AsTask().WaitAsync(Bound)).Changed);
        }

        Assert.Equal(1, ReceiptPages(database));
    }

    // The write ended without its place: its ID is unknown, and it left no page, no charge, no position and no write.
    private static async Task ExpectNothingLeftAsync(EngineDatabase database, LatticeOperationId id, long charged, LatticePosition position)
    {
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await database.GetOperationStatusAsync(id)).State);
        Assert.Equal(1, ReceiptPages(database));
        Assert.True(database.InspectHeld().Charged <= charged, "The write that ended without its place left a charge in the budget.");
        Assert.Equal(position, database.Position);
        Assert.Equal(0, database.Counters.QueuedWrites);
    }

    // A write that waited for its place when the close began ends within the bound, refused for memory, as nothing
    // frees room for the page, or with the close.
    private static async Task ExpectEndedForCloseAsync(Task<LatticeWriteResult> write)
    {
        var failure = await Record.ExceptionAsync(() => write.WaitAsync(Bound));

        Assert.True(failure is LatticeException { Error: LatticeErrorEnum.WriteRejected, Limit: LatticeLimitEnum.Memory }
            or ObjectDisposedException, $"The write ended otherwise: {failure?.ToString() ?? "it completed"}.");
    }

    private static int ReceiptPages(EngineDatabase database) =>
        database.InspectHeld().Arrays.Count(array => array.Owner == nameof(OperationReceipts) && array.ElementType == typeof(OperationReceipt));

    private static string Outcome(Task task) => task.IsCompleted ? task.Exception?.InnerException?.ToString() ?? "it completed" : "it had not ended";
}
