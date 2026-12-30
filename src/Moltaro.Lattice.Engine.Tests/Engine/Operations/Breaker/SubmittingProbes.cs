using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Operations.Breaker;

// The interval between a write's new ID and its execution, while OperationSubmitting runs outside the locks and the
// barrier of the close (LatticeDatabaseOptions.OperationSubmitting). Whatever happens in that interval, a close, a
// cancellation, a repeat, a throw or a clock that passes the window, the write executes at most once, never before its
// callback has returned, and leaves no slot, receipt or ID bound behind it.
public sealed class SubmittingProbes
{
    private const long Key = 100;

    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);

    private static async Task<EngineDatabase> OpenAsync(bool durable, ControlledProvider provider, ControlledTime time,
        Action<LatticeOperationId> submitting) =>
        durable
            ? await DurableMaster.OpenAsync(provider, time, submitting, Retention, attempt: TimeSpan.FromHours(1),
                leadership: new ControlledTime())
            : await OperationMaster.OpenAsync(time, submitting, retention: Retention);

    // Every slot of a durable master is a place of an active attempt; a callback that throws must give its slot back,
    // or the write after a full group of such failures waits for a slot that never comes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Writes_whose_callback_throws_more_often_than_a_group_has_slots_leave_no_slot_behind(bool durable)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var failure = new InvalidOperationException("Cannot save the ID.");
        var throws = true;
        await using var master = await OpenAsync(durable, provider, time, _ =>
        {
            if (Volatile.Read(ref throws))
            {
                throw failure;
            }
        });
        var pieces = master.Set<PieceSchema.Piece>();
        var before = master.Position;

        for (var index = 0; index <= CommitGroup.MaxOperations; index++)
        {
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
                pieces.InsertAsync(PieceSchema.Of(Key + index, 8)).AsTask().WaitAsync(Bound)));
        }

        Assert.Equal(before, master.Position);
        Volatile.Write(ref throws, false);
        var result = await pieces.InsertAsync(PieceSchema.Of(Key, 8)).AsTask().WaitAsync(Bound);
        Assert.True(result.Changed);
        if (durable)
        {
            Assert.Equal(result.OperationId, Assert.Single(provider.Journal).OperationId);
        }
    }

    // The callback closes the database and, with wait, waits for the close to end before it returns. The write ends with
    // the close, executes nothing, and the close does not wait for the write that called it.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_close_made_inside_the_callback_ends_the_write_unexecuted_and_completes(bool durable, bool wait)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        EngineDatabase? node = null;
        Task? closing = null;
        LatticeOperationId seen = default;
        var master = await OpenAsync(durable, provider, time, id =>
        {
            seen = id;
            closing = node!.DisposeAsync().AsTask();
            if (wait)
            {
                closing.Wait(Bound);
            }
        });
        node = master;
        try
        {
            var write = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Key, 8)).AsTask();
            var ended = await Assert.ThrowsAnyAsync<Exception>(() => write.WaitAsync(Bound));
            Assert.True(ended is ObjectDisposedException or LatticeException { Error: LatticeErrorEnum.Unavailable },
                $"The write ended with {ended}.");
            await closing!.WaitAsync(Bound);
            Assert.True(seen.IsValid);
            if (durable)
            {
                Assert.DoesNotContain(provider.Journal, entry => entry.OperationId == seen);
                Assert.False(provider.Receipts.ContainsKey(seen));
            }
        }
        finally
        {
            await master.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    // The caller's token is cancelled inside the callback: the write is withdrawn before it executes, and its ID, which
    // the caller saved, still executes the write once when it is repeated.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_cancelled_inside_its_callback_is_withdrawn_and_a_repeat_of_its_id_executes_it_once(bool durable)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        using var cancellation = new CancellationTokenSource();
        LatticeOperationId seen = default;
        await using var master = await OpenAsync(durable, provider, time, id =>
        {
            if (!seen.IsValid)
            {
                seen = id;
                cancellation.Cancel();
            }
        });
        var pieces = master.Set<PieceSchema.Piece>();
        var before = master.Position;

        var write = pieces.InsertAsync(PieceSchema.Of(Key, 8), cancellation.Token).AsTask();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Bound));
        Assert.Equal(before, master.Position);
        Assert.Null(pieces.Get(Key));
        Assert.NotEqual(LatticeOperationStateEnum.Expired, (await master.GetOperationStatusAsync(seen).AsTask().WaitAsync(Bound)).State);

        var repeat = await pieces.InsertAsync(PieceSchema.Of(Key, 8), seen).AsTask().WaitAsync(Bound);
        Assert.Equal(seen, repeat.OperationId);
        Assert.True(repeat.Changed);
        Assert.Equal(repeat.Position, master.Position);
        if (durable)
        {
            Assert.Single(provider.Journal, entry => entry.OperationId == seen);
        }
    }

    // A repeat made inside the callback, which then throws. On a durable master the repeat joins the write and fails
    // with it; on a MemoryOnly master it executes as the write. Either way the write executes at most once, and a repeat
    // made afterwards gets that one outcome, or executes the write once if it never ran.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_made_inside_a_callback_that_then_throws_never_lets_the_write_execute_twice(bool durable)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var failure = new InvalidOperationException("Cannot save the ID.");
        EngineDatabase? node = null;
        Task<LatticeWriteResult>? inside = null;
        LatticeOperationId seen = default;
        await using var master = await OpenAsync(durable, provider, time, id =>
        {
            if (inside is not null)
            {
                return;
            }

            seen = id;
            inside = node!.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Key, 8), id).AsTask();
            throw failure;
        });
        node = master;
        var pieces = master.Set<PieceSchema.Piece>();
        var before = master.Position;

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pieces.InsertAsync(PieceSchema.Of(Key, 8)).AsTask().WaitAsync(Bound)));
        LatticeWriteResult? executed = null;
        try
        {
            executed = await inside!.WaitAsync(Bound);
        }
        catch (Exception repeatFailure) when (durable)
        {
            Assert.Same(failure, repeatFailure);
        }

        var later = await pieces.InsertAsync(PieceSchema.Of(Key, 8), seen).AsTask().WaitAsync(Bound);
        if (executed is { } once)
        {
            Assert.Equal(once, later);
        }

        Assert.Equal(seen, later.OperationId);
        Assert.Equal(before.Sequence + 1, master.Position.Sequence);
        if (durable)
        {
            Assert.Single(provider.Journal, entry => entry.OperationId == seen);
        }
    }

    // The callback runs longer than the window of the generation of its new ID. On a durable master the ID is the write's
    // attempt from the moment it is minted, so the write executes once. A MemoryOnly master admits the ID only once the
    // callback has returned, so the write is refused as expired and never executes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_whose_callback_outlasts_the_window_of_its_new_id_executes_once_on_a_durable_master_and_never_on_a_MemoryOnly_one(bool durable)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        LatticeOperationId seen = default;
        await using var master = await OpenAsync(durable, provider, time, id =>
        {
            seen = id;
            time.Advance(Retention + (2 * WriteCoordinator.GenerationDuration));
        });
        var pieces = master.Set<PieceSchema.Piece>();
        var before = master.Position;

        var write = pieces.InsertAsync(PieceSchema.Of(Key, 8)).AsTask();
        if (!durable)
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.OperationExpired, refused.Error);
            Assert.Equal(seen, refused.OperationId);
            Assert.Equal(before, master.Position);
            Assert.Null(pieces.Get(Key));
            return;
        }

        var result = await write.WaitAsync(Bound);
        Assert.Equal(seen, result.OperationId);
        Assert.True(result.Changed);
        Assert.NotNull(pieces.Get(Key));
        Assert.Single(provider.Journal, entry => entry.OperationId == seen);
    }
}
