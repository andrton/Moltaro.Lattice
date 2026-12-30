using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// An advisory lock covers a write whose caller was told that its outcome is unknown: the next holder gets the name only
// once the write is settled, and then reads it if it is in the store.
public sealed class ToldLockTests
{
    private const string Team = "team";

    private static readonly TimeSpan SlowPeer = new LatticeDatabaseOptions().SlowPeerTimeout;

    private readonly StoreWithStandby _store = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lock_released_on_the_master_after_a_told_write_goes_to_the_next_holder_only_once_the_write_is_settled(bool reaches)
    {
        await using var master = await _store.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var handle = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var lost = handle.LockLostToken;
        _store.LoseStandby(reaches);
        await _store.TellAsync(master, pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask());

        var release = handle.DisposeAsync().AsTask();
        var next = master.Locks.AcquireExclusiveAsync(Team, ReplicationNodes.BeyondTheBound).AsTask();
        await _store.PassWindowsAsync(master, windows: 1);
        Assert.Null(await master.Locks.TryAcquireExclusiveAsync(Team));
        Assert.False(release.IsCompleted, "The release ended although a write made under the lock is not settled.");

        // The release itself waits no longer than SlowPeerTimeout, and says that the lock is lost.
        await _store.Time.AdvanceOnceArmedAsync(SlowPeer, SlowPeer);
        await release.WaitAsync(Bound);
        await Eventually.HoldsAsync(() => lost.IsCancellationRequested, "The holder was not told that its lock is lost.");
        await _store.PassWindowsAsync(master, windows: 1);
        Assert.False(next.IsCompleted, "The lock went to the next holder before the write was settled.");

        _store.ReturnStandby();
        await using var granted = await _store.DriveToResultAsync(next);
        Assert.Equal(reaches ? 4 : null, pieces.Get(1L)?.Name.Length);
    }

    // The child gives its lock up, or loses it with its link, which it ends when its own SlowPeerTimeout passes first.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task A_lock_of_a_child_goes_to_another_node_only_once_the_write_the_child_was_told_about_is_settled(bool linkEnds, bool reaches)
    {
        var delivery = new ControlledTime();
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master, slowPeer: linkEnds ? SlowPeer : null, delivery: delivery);
        await using var other = await _store.OpenChildAsync(master);
        var handle = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        _store.LoseStandby(reaches);
        var write = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var id = _store.LastId;
        var release = Task.CompletedTask;
        if (linkEnds)
        {
            await _store.NotConfirmedAsync();
            await delivery.AdvanceOnceArmedAsync(SlowPeer, SlowPeer);
            await FailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, id);
        }
        else
        {
            await _store.TellAsync(master, write);
            release = handle.DisposeAsync().AsTask();
        }

        var next = other.Locks.AcquireExclusiveAsync(Team, ReplicationNodes.BeyondTheBound).AsTask();
        await _store.PassWindowsAsync(master, windows: 2);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Null(await other.Locks.TryAcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound));
        Assert.False(next.IsCompleted, "The lock went to another node before the write was settled.");
        Assert.Equal(linkEnds, release.IsCompleted);

        _store.ReturnStandby();
        await using var granted = await _store.DriveToResultAsync(next);
        Assert.Equal(reaches ? 4 : null, other.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        await release.WaitAsync(Bound);
        await handle.DisposeAsync().AsTask().WaitAsync(Bound);
    }

    // The release that has no answer in time ends the link of its child, and every lock of a child stands on its link.
    [Fact]
    public async Task Every_holder_of_a_child_learns_that_its_lock_is_lost_when_a_release_of_that_child_waits_too_long_for_a_told_write()
    {
        // The locks of the child wait on a clock of their own, so its write, on one that stands still, does not end the link.
        var operations = new ControlledTime();
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master, slowPeer: SlowPeer, delivery: new ControlledTime(), operations: operations);
        await using var other = await _store.OpenChildAsync(master);
        var given = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var kept = await child.Locks.AcquireExclusiveAsync("kept").AsTask().WaitAsync(Bound);
        var shared = await child.Locks.AcquireSharedAsync("shared").AsTask().WaitAsync(Bound);
        await using var elsewhere = await other.Locks.AcquireSharedAsync("shared").AsTask().WaitAsync(Bound);
        _store.LoseStandby();
        await _store.TellAsync(master, child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask());
        Assert.False(kept.LockLostToken.IsCancellationRequested, "A lock was lost before anything was released.");

        var release = given.DisposeAsync().AsTask();
        await operations.AdvanceOnceArmedAsync(SlowPeer, SlowPeer);
        await release.WaitAsync(Bound);
        await Eventually.HoldsAsync(() => kept.LockLostToken.IsCancellationRequested && shared.LockLostToken.IsCancellationRequested,
            "A holder of the child was not told that its lock is lost.");
        Assert.False(elsewhere.LockLostToken.IsCancellationRequested, "A holder on another child lost its lock.");

        _store.ReturnStandby();
        await _store.DriveAsync(() => master.Counters.QueuedWrites == 0, "The told write was not settled.");
        await kept.DisposeAsync().AsTask().WaitAsync(Bound);
        await shared.DisposeAsync().AsTask().WaitAsync(Bound);
    }
}
