using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Protection;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Protection;

// How the protection of the reads of one load ends (docs/design/arena-protocol.md, "The end of a load").
public class EndedLoadTests
{
    [Fact]
    public async Task A_load_ends_once_the_reads_inside_have_left_and_refuses_every_later_one_for_good()
    {
        var lifecycle = Ready();
        var ended = new ReadEpochs(lifecycle);
        var inside = ended.TryEnter();

        lifecycle.BeginReload();
        var ending = ended.EndAsync(CancellationToken.None);

        Assert.False(ending.IsCompleted);
        Assert.False(ended.HasEnded);
        Assert.Equal(ReadEpochs.Refused, ended.TryEnter());

        ended.Exit(inside);
        await ending.WaitAsync(Bound);
        Assert.True(ended.HasEnded);

        // The next load is served: the mark has gone, and a late read still holds a reference to the ended one.
        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);
        Assert.Equal(ReadEpochs.Refused, ended.TryEnter());
        Assert.Equal(ReadEpochs.Refused, ended.TryEnterView());
        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => ended.Enter()).Error);
        Assert.NotEqual(ReadEpochs.Refused, new ReadEpochs(lifecycle).TryEnter());
    }

    [Fact]
    public async Task The_end_of_a_load_finds_a_read_in_any_slot()
    {
        var lifecycle = Ready();
        var epochs = new ReadEpochs(lifecycle);
        var inside = Enumerable.Range(0, epochs.SlotCount).Select(_ => epochs.TryEnter()).ToList();
        Assert.Equal(epochs.SlotCount, inside.Distinct().Count());

        lifecycle.BeginReload();
        foreach (var slot in inside)
        {
            Assert.False(epochs.EndAsync(new CancellationToken(canceled: true)).IsCompletedSuccessfully, $"The load ended while a read held the slot {slot}.");
            epochs.Exit(slot);
        }

        await epochs.EndAsync(CancellationToken.None).WaitAsync(Bound);
    }

    [Fact]
    public async Task A_view_inside_is_known_as_one_and_holds_back_what_is_retired_as_a_read_does()
    {
        var lifecycle = Ready();
        var epochs = new ReadEpochs(lifecycle);
        var read = epochs.TryEnter();
        Assert.False(epochs.HoldsView);

        var view = epochs.TryEnterView();
        Assert.True(epochs.HoldsView);

        epochs.Exit(read);
        var entered = epochs.Current;
        Assert.Equal(entered - 1, epochs.Advance());
        Assert.True(epochs.HasReadsBefore(epochs.Current));

        epochs.Exit(view);
        Assert.False(epochs.HoldsView);
        Assert.False(epochs.HasReadsBefore(epochs.Current));

        lifecycle.BeginReload();
        await epochs.EndAsync(CancellationToken.None).WaitAsync(Bound);
        Assert.False(epochs.HoldsView);
    }

    private static InstanceLifecycle Ready()
    {
        var lifecycle = new InstanceLifecycle(new object());
        lifecycle.Enter(LatticeDatabaseStateEnum.Ready);

        return lifecycle;
    }
}
