using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Engine.Batches.BatchSchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;

// The precedence of the outcomes of a read by key.
// - At its entry: Closed (ObjectDisposedException) over Faulted (Unavailable).
// - Inside the protection, waiting for the position of a publication that has made its stores: Faulted
//   (Unavailable) over cancelled (OperationCanceledException), and Closed is no condition: the read returns
//   what the publication shows once it goes on.
// The publication of the batch of BatchSchema on a master is held before its position (HeldPublication).
// The read switch of the engine (EngineDatabase.ArmReadSwitch) runs on the thread of the read inside the
// protection, before the read takes its entry, so that the test makes both conditions hold there before
// the read decides: it cancels the token, fails the publication and waits until the instance has marked
// its fault (the place AfterFault), or closes the instance.
public sealed class ReadPrecedenceTests
{
    [Fact]
    public async Task A_read_on_an_instance_that_faulted_and_then_closed_reports_ObjectDisposedException()
    {
        await using var master = await PieceSchema.OpenAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, name: 8));
        await MasterFault.FaultAsync(master, id: 2);

        await master.CloseAsync().AsTask().WaitAsync(Bound);

        Assert.Throws<ObjectDisposedException>(() => pieces.Get(1L));
    }

    [Fact]
    public async Task A_read_waiting_for_a_publication_reports_Unavailable_when_its_token_is_cancelled_and_the_publication_fails()
    {
        await using var nodes = await BatchNodes.OpenAsync("master");
        var master = nodes.Master;
        using var cancellation = new CancellationTokenSource();
        using var held = HeldPublication.Arm(master, PublicationPointEnum.BeforePosition);
        var commit = OwnThread.Run(() => OwnThread.Wait(Members(master).CommitAsync(nodes.Session)));
        await held.ReachedAsync();
        using var fault = HeldPublication.Arm(master, PublicationPointEnum.AfterFault);
        var bothHeld = false;

        master.ArmReadSwitch(_ =>
        {
            cancellation.Cancel();
            held.Fail();
            fault.ReachedAsync().GetAwaiter().GetResult();
            bothHeld = true;
        });

        var reading = OwnThread.Run(() => OwnThread.Wait(master.Set<Item>().GetAsync(1L, new LatticeSession(), cancellation.Token)));

        var refused = await Assert.ThrowsAsync<LatticeException>(() => reading.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        Assert.True(bothHeld);

        fault.Release();
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, (await Assert.ThrowsAsync<LatticeException>(() => commit.WaitAsync(Bound))).Error);
    }

    [Fact(Skip = InstanceLifecycle.NotBuilt)]
    public async Task A_read_waiting_for_a_publication_reports_Unavailable_when_the_publication_fails_and_the_instance_then_closes()
    {
        await using var nodes = await BatchNodes.OpenAsync("master");
        var master = nodes.Master;
        using var held = HeldPublication.Arm(master, PublicationPointEnum.BeforePosition);
        var commit = OwnThread.Run(() => OwnThread.Wait(Members(master).CommitAsync(nodes.Session)));
        await held.ReachedAsync();
        using var fault = HeldPublication.Arm(master, PublicationPointEnum.AfterFault);
        Task? closing = null;

        master.ArmReadSwitch(_ =>
        {
            held.Fail();
            fault.ReachedAsync().GetAwaiter().GetResult();
            closing = OwnThread.Run(() => master.CloseAsync().AsTask()).Unwrap();
            Assert.True(SpinWait.SpinUntil(() => master.State == LatticeDatabaseStateEnum.Closed, Bound));
        });

        try
        {
            var reading = OwnThread.Run(() => master.Set<Item>().Get(2L));

            var refused = await Assert.ThrowsAsync<LatticeException>(() => reading.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        }
        finally
        {
            fault.Release();
            await commit.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(Bound);

            if (closing is not null)
            {
                await closing.WaitAsync(Bound);
            }
        }
    }

    [Fact]
    public async Task A_read_waiting_for_a_publication_returns_the_state_after_it_when_the_instance_closes_meanwhile()
    {
        await using var nodes = await BatchNodes.OpenAsync("master");
        var master = nodes.Master;
        var s = nodes.NextSequence;
        using var held = HeldPublication.Arm(master, PublicationPointEnum.BeforePosition);
        var commit = OwnThread.Run(() => OwnThread.Wait(Members(master).CommitAsync(nodes.Session)));
        await held.ReachedAsync();

        var reading = await HeldRead.StartAtTheRootAsync(master, () => master.Set<Item>().Get(1L));

        // The close publishes Closed within its call, and does not end while the read waits.
        var closing = master.CloseAsync().AsTask();
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        Assert.False(reading.IsCompleted);

        held.Release();

        Assert.Equal(After(1), StateOf(await reading.WaitAsync(Bound)));
        Assert.Equal(s, PositionSequence.Of((await commit.WaitAsync(Bound)).Position));
        await closing.WaitAsync(Bound);
    }
}
