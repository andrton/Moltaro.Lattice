using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A child can be back before its master noticed that it was gone: the network ended the child's side of the connection
// alone. The master's clock of silence never moves here, so only the return can end what stands on its side.
public sealed class OldConnectionTests
{
    [Fact]
    public async Task A_child_that_returns_while_its_old_connection_stands_ends_it_and_gets_the_lock_it_held()
    {
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link, ReturningByItself());
        await using var before = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var lost = before.LockLostToken;

        link.Passes[0].LoseChildSide();
        await ResumedAsync(child, link);

        await link.Passes[0].MasterEndedAsync();
        await using var again = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        await MasterServesAsync(master, 1);
        Assert.True(lost.IsCancellationRequested);
        Assert.False(again.LockLostToken.IsCancellationRequested);
        Assert.Null(await master.Locks.TryAcquireExclusiveAsync(Team));
    }

    // The master has received the write whole and stands just before it takes it in. The return of the child ends the old
    // connection there, so the write runs neither before nor after the lock is granted again.
    [Fact]
    public async Task A_write_of_the_old_connection_that_the_master_had_not_taken_in_never_runs_once_the_lock_is_granted_again()
    {
        using var taking = new HeldEngineCallback();
        await using var master = await OpenMasterAsync(_ => taking.Hold());
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link, ReturningByItself());
        await using var before = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var writing = InsertAsync(child, 1);
        await taking.ReachedAsync(writing);

        link.Passes[0].LoseChildSide();
        await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        await ResumedAsync(child, link);
        await using var again = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        Assert.False(taking.HasContinued);
        var position = master.Position;

        taking.Release();
        await MasterServesAsync(master, 1);
        Assert.Equal(position, master.Position);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
    }

    // Two instances at one position are two children: neither return ends the connection of the other.
    [Fact]
    public async Task The_return_of_a_child_ends_no_connection_of_another_child_at_the_same_position()
    {
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var otherLink = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link, ReturningByItself());
        await using var other = await OpenChildAsync(otherLink, ReturningByItself());
        await using var held = await other.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);

        link.Passes[0].LoseChildSide();
        await ResumedAsync(child, link);
        await link.Passes[0].MasterEndedAsync();

        await MasterServesAsync(master, 2);
        Assert.False(held.LockLostToken.IsCancellationRequested);
        Assert.Null(await child.Locks.TryAcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound));
        Assert.Equal(1, otherLink.Attempts);
    }

    private static Task<EngineDatabase> OpenMasterAsync(Action<Action>? beforeRegistration = null) =>
        ReplicationNodes.OpenMasterAsync(ChildSilence.MasterOptions(PieceSchema.Schema),
            new EngineTestInputs { Time = new StillTime(), BeforeForwardedRegistration = beforeRegistration });
}
