using Moltaro.Lattice.Engine.Lifecycle;

namespace Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;

// The lifecycle of an instance (InstanceLifecycle) is one word: the phase and the end marks Faulted, Lost
// and Closed, read together as one LifecycleState. The phase moves on; an end mark is set once and stays;
// the public state is Closed when closed, otherwise Faulted when faulted, otherwise the phase; the loss of
// the master is no public state and refuses no read.
public sealed class InstanceLifecycleTests
{
    [Fact]
    public void A_new_lifecycle_is_Created_and_its_state_follows_the_phases_it_enters()
    {
        var lifecycle = new InstanceLifecycle(this);

        Assert.Equal(LatticeDatabaseStateEnum.Created, lifecycle.Read().State);

        foreach (var phase in new[]
        {
            LatticeDatabaseStateEnum.Connecting,
            LatticeDatabaseStateEnum.Loading,
            LatticeDatabaseStateEnum.CatchingUp,
            LatticeDatabaseStateEnum.Ready,
        })
        {
            lifecycle.Enter(phase);

            Assert.Equal(phase, lifecycle.Read().Phase);
            Assert.Equal(phase, lifecycle.Read().State);
        }
    }

    [Fact]
    public void Only_the_first_close_and_the_first_fault_report_that_they_set_their_mark()
    {
        var lifecycle = new InstanceLifecycle(this);
        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);

        Assert.True(lifecycle.TryFault());
        Assert.False(lifecycle.TryFault());
        Assert.True(lifecycle.TryClose());
        Assert.False(lifecycle.TryClose());

        var state = lifecycle.Read();

        Assert.True(state.IsFaulted);
        Assert.True(state.IsClosed);
    }

    [Theory]
    [InlineData(LatticeDatabaseStateEnum.Loading, true, false, LatticeDatabaseStateEnum.Faulted)]
    [InlineData(LatticeDatabaseStateEnum.Ready, true, false, LatticeDatabaseStateEnum.Faulted)]
    [InlineData(LatticeDatabaseStateEnum.Ready, true, true, LatticeDatabaseStateEnum.Closed)]
    [InlineData(LatticeDatabaseStateEnum.Connecting, false, true, LatticeDatabaseStateEnum.Closed)]
    public void The_public_state_is_Closed_over_Faulted_and_Faulted_over_the_phase(
        LatticeDatabaseStateEnum phase, bool faulted, bool closed, LatticeDatabaseStateEnum expected)
    {
        var lifecycle = new InstanceLifecycle(this);
        lifecycle.Enter(phase);

        if (faulted)
        {
            lifecycle.TryFault();
        }

        if (closed)
        {
            lifecycle.TryClose();
        }

        Assert.Equal(expected, lifecycle.Read().State);
        Assert.Equal(phase, lifecycle.Read().Phase);
    }

    [Fact]
    public void A_phase_entered_after_the_end_marks_keeps_them()
    {
        var lifecycle = new InstanceLifecycle(this);
        lifecycle.Enter(LatticeDatabaseStateEnum.Loading);
        lifecycle.TryFault();
        lifecycle.TryClose();

        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);

        var state = lifecycle.Read();

        Assert.Equal(LatticeDatabaseStateEnum.Ready, state.Phase);
        Assert.True(state.IsFaulted);
        Assert.True(state.IsClosed);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, state.State);
    }

    [Fact]
    public void A_read_is_refused_with_Unavailable_after_a_fault_and_with_ObjectDisposedException_once_closed()
    {
        var lifecycle = new InstanceLifecycle(this);
        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);

        lifecycle.TryFault();
        var faulted = lifecycle.Read();
        lifecycle.TryClose();
        var closed = lifecycle.Read();

        Assert.True(faulted.RefusesReads);
        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(faulted.ThrowIfEnded).Error);
        Assert.True(closed.RefusesReads);
        Assert.Throws<ObjectDisposedException>(closed.ThrowIfEnded);
    }

    [Fact]
    public void A_reload_refuses_reads_until_the_child_is_Ready_again_and_does_not_end_the_instance()
    {
        var lifecycle = new InstanceLifecycle(this);
        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);

        lifecycle.BeginReload();
        var loading = lifecycle.Read();
        lifecycle.Enter(LatticeDatabaseStateEnum.CatchingUp);
        var catchingUp = lifecycle.Read();
        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);

        Assert.Equal(LatticeDatabaseStateEnum.Loading, loading.State);
        Assert.All([loading, catchingUp], state =>
        {
            Assert.True(state.RefusesReads);
            Assert.True(state.IsReloading);
            Assert.False(state.HasEnded);
            state.ThrowIfEnded();
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(state.ReadRefusal()).Error);
        });
        Assert.False(lifecycle.Read().RefusesReads);
    }

    [Fact]
    public void A_state_read_once_keeps_what_it_read_when_a_mark_is_set_after_it()
    {
        var lifecycle = new InstanceLifecycle(this);
        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);
        var before = lifecycle.Read();

        lifecycle.TryClose();

        Assert.False(before.IsClosed);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, before.State);
        Assert.True(lifecycle.Read().IsClosed);
    }
}
