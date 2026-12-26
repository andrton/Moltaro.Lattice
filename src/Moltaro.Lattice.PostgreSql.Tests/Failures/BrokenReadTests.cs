using System.Text;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Memory;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Positions;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// A read of the journal or of the base whose connection ends, or which is given up, with rows left unread: its failure
// comes out, never what the end of the read met. What is read holds a small entity, a large one, one full of a text and a
// small one, and the proxy holds the answer from the text on, so that each break falls between two rows on any path.
public sealed class BrokenReadTests(PostgreSqlDatabase database) : IClassFixture<PostgreSqlDatabase>
{
    private const string Mark = "the answer is held from here on ";

    // More than the 64 KiB in which the proxy forwards: what comes before the large entity passes whole.
    private const int Large = 256 * 1024;

    // The entity a master with an unlisted delete keeps, the first of the four that are read, and the one written after.
    private const long Kept = UnsavedChanges.PageIds + 2;
    private const long First = 2001;
    private const long After = 3001;

    [PostgreSqlTheory]
    [InlineData("journal")]
    [InlineData("base")]
    public async Task An_open_whose_connection_ends_in_the_middle_of_a_read_reports_Unavailable_with_what_ended_it(string read)
    {
        var unavailable = await Assert.ThrowsAsync<LatticeException>(() =>
            BreakOpenAsync($"{read}_cut", ofBase: read == "base", (proxy, _) => proxy.Cut()));

        Assert.Equal(LatticeErrorEnum.Unavailable, unavailable.Error);
        Assert.IsType<NpgsqlException>(unavailable.InnerException);
    }

    [PostgreSqlTheory]
    [InlineData("journal")]
    [InlineData("base")]
    public async Task An_open_whose_time_passes_in_the_middle_of_a_read_reports_Unavailable(string read)
    {
        var unavailable = await Assert.ThrowsAsync<LatticeException>(() =>
            BreakOpenAsync($"{read}_late", ofBase: read == "base", (_, time) =>
            {
                time.Advance(new LatticeDatabaseOptions().OpenTimeout);
                time.DeliverDueTimers();
            }));

        Assert.Equal(LatticeErrorEnum.Unavailable, unavailable.Error);
        Assert.IsAssignableFrom<OperationCanceledException>(unavailable.InnerException);
    }

    [PostgreSqlTheory]
    [InlineData("journal")]
    [InlineData("base")]
    public async Task A_read_cancelled_in_its_middle_ends_as_cancelled(string read)
    {
        var store = $"{read}_cancelled";
        var token = TestContext.Current.CancellationToken;
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await StoreAsync(proxy, store, ofBase: read == "base");
        var reads = new CountedReads(new LatticePostgreSqlProvider(proxy.ConnectionString, store));
        var session = await reads.OpenAsync(null, AnyCatalog.Accepted, 0, token);
        proxy.HoldRepliesFrom(Mark);
        using var caller = new CancellationTokenSource();
        var reading = read == "base"
            ? ReadAsync(session.ReadBaseAsync(caller.Token))
            : ReadAsync(session.ReadJournalAsync(session.HeadAtOpen.BaseSequence, session.HeadAtOpen.Sequence, caller.Token));
        await InTheMiddleAsync(proxy, reads, reading);

        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TestWait.Bound));

        // The connection ended with the read.
        await Record.ExceptionAsync(() => session.CloseAsync(token).AsTask());
    }

    // A running master reads the journal for the deletes it had no memory to list, on the connection of its base, and reads
    // the base no more. The checkpoint fails and nothing else: the writes and the next checkpoint go on, also when the
    // connection of the leadership ended with it.
    [PostgreSqlTheory]
    [InlineData("checkpoint_cut", false)]
    [InlineData("checkpoint_and_leader_cut", true)]
    public async Task A_checkpoint_whose_connection_ends_in_the_middle_of_its_read_of_the_journal_reports_Unavailable_and_the_next_one_saves_everything(
        string store, bool everyConnection)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        var reads = new CountedReads(new LatticePostgreSqlProvider(proxy.ConnectionString, store));
        await using (var master = await OpenWithUnlistedDeleteAsync(reads))
        {
            var unlisted = master.UnlistedSince;
            await InsertReadAsync(master);
            proxy.HoldRepliesFrom(Mark);
            var checkpoint = master.CheckpointAsync(TestContext.Current.CancellationToken);
            await InTheMiddleAsync(proxy, reads, checkpoint);
            if (everyConnection)
            {
                proxy.Cut();
                proxy.Restore();
            }
            else
            {
                proxy.CutHeld();
            }

            var failure = await Record.ExceptionAsync(() => checkpoint.WaitAsync(TestWait.Bound));
            Assert.Equal((LatticeDatabaseStateEnum.Ready, unlisted), (master.State, master.UnlistedSince));
            await InsertAsync(master, After);
            var saved = await master.CheckpointAsync(TestContext.Current.CancellationToken);
            Assert.Equal((PositionSequence.Of(master.Position), null), (saved.Position, master.UnlistedSince));

            var unavailable = Assert.IsType<LatticeException>(failure);
            Assert.Equal(LatticeErrorEnum.Unavailable, unavailable.Error);
            Assert.IsType<NpgsqlException>(unavailable.InnerException);
        }

        await using var reopened = await LatticeDatabase.OpenAsync(Blobs.Options(database.Provider(store)));
        Assert.Equal([Kept, First, First + 1, First + 2, First + 3, After],
            reopened.Set("Blob").Enumerate().Select(blob => blob.Get<long>("Id")).Order());
    }

    // Opens the store and breaks the open while it reads there. Its time does not pass by itself.
    private async Task BreakOpenAsync(string store, bool ofBase, Action<NetworkProxy, ControlledTime> breakRead)
    {
        await using var proxy = new NetworkProxy(database.ConnectionString);
        await StoreAsync(proxy, store, ofBase);
        var time = new ControlledTime();
        var reads = new CountedReads(new LatticePostgreSqlProvider(proxy.ConnectionString, store));
        await using var master = EngineDatabase.Create(Blobs.Options(reads), new EngineTestInputs { DeliveryTime = time });
        proxy.HoldRepliesFrom(Mark);
        var open = master.OpenAsync(TestContext.Current.CancellationToken).AsTask();
        await InTheMiddleAsync(proxy, reads, open);

        breakRead(proxy, time);

        await open.WaitAsync(TestWait.Bound);
    }

    // A store whose journal, or whose base, holds what is read.
    private async Task StoreAsync(NetworkProxy proxy, string store, bool ofBase)
    {
        var writer = await LatticeDatabase.OpenAsync(Blobs.Options(new LatticePostgreSqlProvider(proxy.ConnectionString, store), TestWait.Bound));
        await InsertReadAsync(writer);
        if (ofBase)
        {
            await writer.CloseAsync();
        }
        else
        {
            // The close cannot save the base, so that the next open reads the journal.
            proxy.Cut();
            await Record.ExceptionAsync(() => writer.CloseAsync().AsTask());
            proxy.Restore();
            await Eventually.HoldsAsync(async _ => !await database.StoreLockHeldAsync(store), "The writer still holds the store.");
        }
    }

    private static async Task ReadAsync<T>(IAsyncEnumerable<T> read)
    {
        await foreach (var _ in read)
        {
        }
    }

    // Returns once the engine has taken something of the read and the rest of the answer is held.
    private static async Task InTheMiddleAsync(NetworkProxy proxy, CountedReads reads, Task reading)
    {
        await Eventually.HoldsAsync(() => reading.IsCompleted || (reads.Taken > 0 && proxy.HeldReplies == 1),
            () => $"The read did not come to its middle: {reads.Taken} taken, {proxy.HeldReplies} answers held.");
        Assert.False(reading.IsCompleted, $"The read ended before it was broken: {reading.Exception?.InnerException}");
    }

    // A master whose store holds the entity Kept in its base and the delete of another that it did not list: the deletes
    // before it filled the page of its IDs, and its memory had no room for another page (UnsavedChanges.Record).
    private static async Task<EngineDatabase> OpenWithUnlistedDeleteAsync(ILatticePersistenceProvider provider)
    {
        const int Stored = UnsavedChanges.PageIds + 2;
        var master = EngineDatabase.Create(Blobs.Options(provider, TestWait.Bound, memory: 32 * 1024 * 1024), new EngineTestInputs());
        try
        {
            await master.OpenAsync();
            var blobs = master.Set("Blob");
            var insert = master.CreateWriteBatch();
            for (var id = 1; id <= Stored; id++)
            {
                insert.Insert(Blobs.Blob(blobs, id, bytes: 8));
            }

            await insert.CommitAsync();
            await master.CheckpointAsync(TestContext.Current.CancellationToken);
            var delete = master.CreateWriteBatch();
            for (var id = 1L; id <= UnsavedChanges.PageIds; id++)
            {
                delete.Delete("Blob", id);
            }

            await delete.CommitAsync();

            // Room for the delete and less than a page of IDs.
            var room = UnsavedChanges.PageIds * sizeof(long) * 3 / 4;
            var held = (master.Budget.Limit - master.Budget.Charged - room) / 8 * 8;
            using (master.HoldBudgetBacking(checked((int)held - RuntimeLayout.ArrayHeaderBytes)))
            {
                await blobs.DeleteAsync(UnsavedChanges.PageIds + 1L);
            }

            Assert.NotNull(master.UnlistedSince);
            return master;
        }
        catch
        {
            await master.DisposeAsync();
            throw;
        }
    }

    // One write each, so that the journal has them in this order as the base has.
    private static async Task InsertReadAsync(ILatticeDatabase master)
    {
        var blobs = master.Set("Blob");
        await InsertAsync(master, First);
        await blobs.InsertAsync(Blobs.Blob(blobs, First + 1, Large));
        await blobs.InsertAsync(new LatticeRecord(blobs.EntityType)
        {
            ["Id"] = First + 2,
            ["Data"] = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Mark, Large / Mark.Length))),
        });
        await InsertAsync(master, First + 3);
    }

    private static async Task InsertAsync(ILatticeDatabase master, long id)
    {
        var blobs = master.Set("Blob");
        await blobs.InsertAsync(Blobs.Blob(blobs, id, bytes: 8));
    }
}
