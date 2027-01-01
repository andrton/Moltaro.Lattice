using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// A master with two children that decided a write of the first and has no reply of it recorded yet, held there by the test.
// The second asks for nothing: once it knows of the end of its master, the connection of the first could have ended too.
// The master gives signs of life and ends slow peers on clocks that only the test moves, so nothing else ends a connection.
internal sealed class HeldReplyNodes : IAsyncDisposable
{
    private readonly HeldEngineCallback _reply = new();

    private bool _armed;

    private int _held;

    private bool _failing;

    private bool _lost;

    private EngineDatabase? _child;

    private EngineDatabase? _other;

    private FrameRelay? _link;

    private HeldReplyNodes(FaultKindEnum kind) => Faulting = new FaultingMaster(kind);

    public FaultingMaster Faulting { get; }

    public ControlledTime Delivery { get; } = new();

    public ControlledTime Silence { get; } = new();

    public EngineDatabase Master { get; private set; } = null!;

    public EngineDatabase Child => _child!;

    // What the master sent to the child whose reply is held.
    public IReadOnlyList<WireFrame> Sent => _link!.FromMaster;

    public bool IsToldOfTheEnd => Sent.Any(frame => frame.Kind == FrameKindEnum.Closed);

    public static async Task<HeldReplyNodes> OpenAsync(FaultKindEnum kind)
    {
        var nodes = new HeldReplyNodes(kind);
        try
        {
            await nodes.OpenAsync();
            return nodes;
        }
        catch
        {
            await nodes.DisposeAsync();
            throw;
        }
    }

    // The child sends the write, and the master holds the thread that is about to record its reply.
    public async Task<Task<T>> HoldTheReplyAsync<T>(Func<EngineDatabase, Task<T>> write)
    {
        Volatile.Write(ref _armed, true);
        var writing = write(Child);
        await _reply.ReachedAsync(writing);
        return writing;
    }

    // As above, once the record of the outcome itself has failed: what the master is about to record takes its place.
    public async Task<Task<T>> HoldTheReplyAfterAFailedRecordAsync<T>(Func<EngineDatabase, Task<T>> write)
    {
        Volatile.Write(ref _failing, true);
        var writing = write(Child);
        await _reply.ReachedAsync(writing);
        return writing;
    }

    // The Faulted master ends the other child. The sender of the held connection then looks twice at what it has to send,
    // once for each sign of life, and the reply is still held when it has.
    public async Task ExpectNotToldOfTheEndAsync(Task writing)
    {
        await Returning.AwayAsync(_other!, LatticeStatusReasonEnum.MasterClosed);
        await Eventually.HoldsAsync(() => IsToldOfTheEnd || ConnectionProbe.Count(Master) == 1, "The Faulted master did not end the connection of its other child.");
        for (var look = 0; look < 2; look++)
        {
            await Eventually.HoldsAsync(() => IsToldOfTheEnd || Silence.HasTimerDueIn(MasterSilence.DefaultInterval),
                "The master does not wait before its next sign of life.");
            ExpectNotToldOfTheEnd();
            var sent = Sent.Count;
            Silence.Advance(MasterSilence.DefaultInterval);
            Silence.DeliverDueTimers();
            await Eventually.HoldsAsync(() => Sent.Count > sent, "The master gave no sign of life.");
        }

        ExpectNotToldOfTheEnd();
        Assert.False(_reply.HasContinued, "The reply was recorded before the test let it go.");
        Assert.False(writing.IsCompleted, "The write ended before its reply was recorded.");
    }

    public void ExpectNotToldOfTheEnd() => Assert.False(IsToldOfTheEnd,
        "The master told its child that it has ended, and so that every write without a reply did not run, while a write it had decided had no reply recorded.");

    public void LetTheReplyGo() => _reply.Release();

    // The master cannot record the held reply either, and has no other to take its place.
    public void LoseTheReply()
    {
        _lost = true;
        Volatile.Write(ref _failing, true);
        _reply.Release();
    }

    // The child has every reply of its master and then its end, which the master tells once.
    public async Task ExpectToldOfTheEndLastAsync()
    {
        await Returning.AwayAsync(Child, LatticeStatusReasonEnum.MasterClosed);
        await ConnectionProbe.NoneAsync(Master);
        Assert.Equal(FrameKindEnum.Closed, Sent[^1].Kind);
        Assert.Single(Sent, frame => frame.Kind == FrameKindEnum.Closed);
        Assert.Equal(1, Volatile.Read(ref _held));
    }

    public async ValueTask DisposeAsync()
    {
        _reply.Release();
        foreach (var child in new[] { _child, _other })
        {
            if (child is not null)
            {
                await child.DisposeAsync().AsTask().WaitAsync(Bound);
            }
        }

        if (_link is not null)
        {
            await _link.DisposeAsync();
        }

        // The write whose refusal was lost stays in the barrier of the close, which no test waits for then.
        if (_lost)
        {
            _ = Master.DisposeAsync().AsTask();
            return;
        }

        await Faulting.DisposeAsync();
    }

    // A child never takes its master for dead: it does not hear it while the clock of the master stands still.
    private static EngineTestInputs ChildInputs() => new() { Time = TimeProvider.System, SilenceTime = new StillTime() };

    private async Task OpenAsync()
    {
        Master = await Faulting.OpenAsync(new EngineTestInputs
        {
            Time = TimeProvider.System,
            OperationTime = Faulting.Operations,
            LeadershipTime = Faulting.Leadership,
            DeliveryTime = Delivery,
            SilenceTime = Silence,
            ChildSilenceTime = new StillTime(),
            BeforeForwardedReply = HoldOnceArmed,
            BeforeReplyRecord = FailOnce,
            DisableBackgroundMaintenance = true,
        });
        _link = FrameRelay.Start(Master.ListenUri!);
        _child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(_link.Address), ChildInputs());
        _other = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(Master.ListenUri!), ChildInputs());
    }

    private void HoldOnceArmed()
    {
        if (Volatile.Read(ref _armed))
        {
            Interlocked.Increment(ref _held);
            _reply.Hold();
        }
    }

    private void FailOnce()
    {
        if (Volatile.Read(ref _failing))
        {
            Volatile.Write(ref _failing, false);
            Volatile.Write(ref _armed, true);
            throw new OutOfMemoryException("The queue of the replies could not grow.");
        }
    }
}
