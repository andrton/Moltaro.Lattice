using Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// A master and a child that holds an exclusive lock, whose time the test moves on both nodes at once. Neither sends a
// sign of life by itself: the test says when each speaks. Time counts from the last byte the master had of the child.
internal sealed class SeveredPair : IAsyncDisposable
{
    private static readonly TimeSpan Tick = ChildSilence.Tick;

    // The wait of the master for the child, and that of the child for the master.
    private readonly ControlledTime _forChild = new();
    private readonly ControlledTime _forMaster = new();
    private EngineDatabase _master = null!;
    private EngineDatabase _child = null!;
    private ILatticeLockHandle _held = null!;
    private long _written;

    public required TimeSpan MasterTimeout { get; init; }
    public required TimeSpan ChildTimeout { get; init; }
    public SeveredLink Link { get; private set; } = null!;
    public TimeSpan Passed { get; private set; }

    public static async Task<SeveredPair> OpenAsync(TimeSpan masterTimeout, TimeSpan childTimeout)
    {
        var pair = new SeveredPair { MasterTimeout = masterTimeout, ChildTimeout = childTimeout };
        pair._master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema, masterTimeout),
            new EngineTestInputs { ChildSilenceTime = pair._forChild, SilenceTime = new ControlledTime() });
        pair.Link = SeveredLink.Start(pair._master.ListenUri!);
        pair._child = await ReplicationNodes.OpenChildAsync(ChildOptions(pair.Link.Address, childTimeout),
            new EngineTestInputs { ChildSilenceTime = new ControlledTime(), SilenceTime = pair._forMaster });
        pair._held = await pair._child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        await pair.SettleAsync();
        return pair;
    }

    public void Pass(TimeSpan time)
    {
        Passed += time;
        Advance(_forChild, time);
        Advance(_forMaster, time);
    }

    // A change stands for any byte of the master. The child has it, and waits anew.
    public async Task MasterSpeaksAsync()
    {
        await _master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(++_written, 8)).AsTask().WaitAsync(Bound);
        await Eventually.HoldsAsync(() => _child.Position == _master.Position && _forMaster.HasTimerDueIn(ChildTimeout),
            "The child does not wait anew after what the master sent.");
    }

    // From now, with both directions severed: the time from the moment another caller can have the lock until the old
    // holder learns that it lost it; negative when it learned first. Each moment is exact to a tick.
    public async Task<TimeSpan> MeasureBothHoldAsync()
    {
        var masterEnds = MasterTimeout - Passed;
        var childEnds = _forMaster.HasTimerDueIn(ChildTimeout) ? ChildTimeout : throw new InvalidOperationException("The child has not just heard its master.");
        var first = masterEnds < childEnds ? masterEnds : childEnds;
        Pass(first - Tick);
        await StillHeldAsync();
        Assert.False(_held.LockLostToken.IsCancellationRequested);
        Pass(Tick);
        if (masterEnds >= childEnds)
        {
            await LostAsync();
            Pass(masterEnds - childEnds - Tick);
            await StillHeldAsync();
            Pass(Tick);
            await using var late = await _master.Locks.AcquireExclusiveAsync(Team, Bound).AsTask().WaitAsync(Bound);
            return childEnds - masterEnds;
        }

        await using var next = await _master.Locks.AcquireExclusiveAsync(Team, Bound).AsTask().WaitAsync(Bound);
        Pass(childEnds - masterEnds - Tick);
        await Task.Delay(50);
        Assert.False(_held.LockLostToken.IsCancellationRequested);
        Pass(Tick);
        await LostAsync();
        return childEnds - masterEnds;
    }

    public async ValueTask DisposeAsync()
    {
        await _held.DisposeAsync().AsTask().WaitAsync(Bound);
        await _child.DisposeAsync();
        await Link.DisposeAsync();
        await _master.DisposeAsync();
    }

    private async Task StillHeldAsync()
    {
        await Task.Delay(50);
        Assert.Null(await _master.Locks.TryAcquireSharedAsync(Team));
    }

    private Task LostAsync() => Eventually.HoldsAsync(() => _held.LockLostToken.IsCancellationRequested, "The child did not learn of its loss.");

    // Nothing of either node is under way.
    private async Task SettleAsync()
    {
        await Task.Delay(50);
        await MasterWaitsForAsync();
        await Eventually.HoldsAsync(() => _forMaster.HasTimerDueIn(ChildTimeout), "The child does not wait for its master.");
    }

    private Task MasterWaitsForAsync() => Eventually.HoldsAsync(() => _forChild.HasTimerDueIn(MasterTimeout), "The master does not wait for its child.");
}
