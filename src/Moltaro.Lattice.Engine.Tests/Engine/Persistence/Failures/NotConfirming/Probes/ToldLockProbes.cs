using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes;

// Who gets a lock while a write made under it is not settled, and what he reads: a repeat that joined the write of
// somebody else counts as a write of the holder (docs/decisions/advisory-locks.md, "Release, uncertain writes and loss").
public sealed class ToldLockProbes
{
    private const string Team = "team";

    private readonly StoreWithStandby _store = new();

    // The holder never made the write: he repeats its ID, and releases the name before it has an outcome. On the master he
    // leaves the repeat too; a child has sent it by then, so its caller gets the outcome.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task A_holder_who_repeated_a_told_write_of_another_node_and_left_keeps_the_name_until_the_write_is_settled(bool throughAChild, bool reaches)
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master);
        await using var other = await _store.OpenChildAsync(master);
        var holder = throughAChild ? child : master;
        _store.LoseStandby(reaches);
        var id = await _store.TellAsync(master, other.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask());

        var handle = await holder.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        using var leaves = new CancellationTokenSource();
        var repeat = holder.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4), id, leaves.Token).AsTask();
        await _store.PassWindowsAsync(holder, windows: 1);
        Assert.False(repeat.IsCompleted, "The repeat ended before the write was settled.");
        await leaves.CancelAsync();
        if (!throughAChild)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repeat.WaitAsync(Bound));
        }

        var release = handle.DisposeAsync().AsTask();
        var shared = other.Locks.AcquireSharedAsync(Team, ReplicationNodes.BeyondTheBound).AsTask();
        await _store.PassWindowsAsync(master, windows: 2);
        Assert.Null(await other.Locks.TryAcquireSharedAsync(Team).AsTask().WaitAsync(Bound));
        Assert.False(shared.IsCompleted, "The name went to another holder before the write was settled.");

        _store.ReturnStandby();
        await using var granted = await _store.DriveToResultAsync(shared);
        Assert.Equal(reaches ? 4 : null, other.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        await release.WaitAsync(Bound);
        Assert.Equal(1, _store.Sends(id));
        if (throughAChild)
        {
            await ExpectOutcomeAsync(repeat, id, reaches);
        }
    }

    // Two shared holders. The child that wrote loses its connection, or closes. It asks for the name again over its new
    // connection, before another child does, and the shared holder that wrote nothing leaves at once.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task A_name_whose_shared_holder_left_with_a_told_write_goes_exclusively_to_nobody_before_the_write_is_settled(bool closes, bool reaches)
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await _store.OpenChildAsync(master, link.Address);
        await using var other = await _store.OpenChildAsync(master);
        var written = await child.Locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
        var beside = await master.Locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
        _store.LoseStandby(reaches);
        var id = await _store.TellAsync(master, child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask());

        Task<ILatticeLockHandle>? again = null;
        Task<LatticeWriteResult>? repeat = null;
        if (closes)
        {
            await child.CloseAsync().AsTask().WaitAsync(Bound);
        }
        else
        {
            var lost = written.LockLostToken;
            link.Cut();
            await Returning.ResumedAsync(child, link);
            Assert.True(lost.IsCancellationRequested, "The child came back and its holder was not told that the lock is lost.");
            repeat = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4), id).AsTask();
            again = child.Locks.AcquireExclusiveAsync(Team, ReplicationNodes.BeyondTheBound).AsTask();
            Assert.Null(await child.Locks.TryAcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound));
        }

        var next = other.Locks.AcquireExclusiveAsync(Team, ReplicationNodes.BeyondTheBound).AsTask();
        await _store.PassWindowsAsync(closes ? master : child, windows: 1);
        await beside.DisposeAsync().AsTask().WaitAsync(Bound);
        await _store.PassWindowsAsync(master, windows: 2);

        // The answer to a later request of the same connection: a grant of the earlier one would have come before it.
        EngineDatabase[] asking = closes ? [other] : [child, other];
        foreach (var node in asking)
        {
            Assert.Null(await node.Locks.TryAcquireSharedAsync(Team).AsTask().WaitAsync(Bound));
        }

        Assert.False(again?.IsCompleted ?? false, "The child has the name again before its earlier write was settled.");
        Assert.False(next.IsCompleted, "Another child has the name before the write was settled.");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        _store.ReturnStandby();
        if (again is not null)
        {
            await using var first = await _store.DriveToResultAsync(again);
            Assert.Equal(reaches ? 4 : null, child.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
            Assert.False(next.IsCompleted, "Two hold the name exclusively.");
        }

        await using var second = await _store.DriveToResultAsync(next);
        Assert.Equal(reaches ? 4 : null, other.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        Assert.Equal(1, _store.Sends(id));
        if (repeat is not null)
        {
            await ExpectOutcomeAsync(repeat, id, reaches);
        }

        await written.DisposeAsync().AsTask().WaitAsync(Bound);
    }

    // Each holder reads a counter and writes one more, and leaves with a write whose outcome he does not know. Every
    // second one is in the store.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_counter_that_each_holder_raises_by_one_loses_no_step_over_many_told_writes(bool throughChildren)
    {
        const int Holders = 12;
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master);
        await using var other = await _store.OpenChildAsync(master);
        var stored = 0;
        Task release = Task.CompletedTask;
        for (var holder = 0; holder < Holders; holder++)
        {
            var node = !throughChildren ? master : holder % 2 == 0 ? child : other;
            var asked = node.Locks.AcquireExclusiveAsync(Team, ReplicationNodes.BeyondTheBound).AsTask();
            if (holder > 0)
            {
                await _store.PassWindowsAsync(master, windows: 1);
                Assert.False(asked.IsCompleted, $"Holder {holder} has the name before the write of the one before him was settled.");
                _store.ReturnStandby();
            }

            var handle = await _store.DriveToResultAsync(asked);
            await release.WaitAsync(Bound);
            var count = node.Set<PieceSchema.Piece>().Get(1L)?.Count ?? 0;
            Assert.Equal(stored, count);

            var next = PieceSchema.Of(1, 4);
            next.Count = count + 1;
            var reaches = holder % 2 == 0;
            _store.LoseStandby(reaches);
            await _store.TellAsync(master, node.Set<PieceSchema.Piece>().UpsertAsync(next).AsTask());
            stored += reaches ? 1 : 0;
            release = handle.DisposeAsync().AsTask();
        }

        _store.ReturnStandby();
        await _store.DriveAsync(release);
        await release;
        await _store.DriveToResultAsync(master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        Assert.Equal(stored, master.Set<PieceSchema.Piece>().Get(1L)?.Count);
    }

    // What a repeat gets that joined the told write, the first of the store.
    private static async Task ExpectOutcomeAsync(Task<LatticeWriteResult> repeat, LatticeOperationId id, bool reaches)
    {
        if (reaches)
        {
            Assert.Equal(1UL, (await repeat.WaitAsync(Bound)).Position.Sequence);
        }
        else
        {
            await DurableMaster.FailureAsync(repeat, LatticeErrorEnum.Unavailable, id);
        }
    }
}
