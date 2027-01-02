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

    // What is about to be recorded in the place of the reply that failed is held.
    private readonly FailingStep _record;

    private bool _armed;

    private int _held;

    private EngineDatabase? _child;

    private EngineDatabase? _other;

    private FrameRelay? _link;

    private HeldReplyNodes(FaultKindEnum kind)
    {
        Faulting = new FaultingMaster(kind);
        _record = new FailingStep("The queue of the replies could not grow.", failed: () => Volatile.Write(ref _armed, true));
    }

    public FaultingMaster Faulting { get; }

    // Holds what the master is about to record after the first held reply, for a test with a second write.
    public HeldEngineCallback NextReply { get; } = new();

    // On the thread that faults the master, before the master begins to end its connections.
    public Action? BeforeFaultNotification { get; set; }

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
        _record.FailAt(1);
        var writing = write(Child);
        await _reply.ReachedAsync(writing);
        return writing;
    }

    // The Faulted master ends the other child. The sender of the held connection then looks twice at what it has to send,
    // once for each sign of life, and the reply, the first held one unless the test names it, is still held when it has.
    public async Task ExpectNotToldOfTheEndAsync(Task writing, HeldEngineCallback? reply = null)
    {
        await Returning.AwayAsync(_other!, LatticeStatusReasonEnum.MasterClosed);
        await Eventually.HoldsAsync(() => IsToldOfTheEnd || ConnectionProbe.Count(Master) == 1, "The Faulted master did not end the connection of its other child.");
        for (var look = 0; look < 2; look++)
        {
            var sent = Sent.Count;
            await Eventually.HoldsAsync(() =>
            {
                // Once more while no sign comes: a sender that has just sent a reply still has the timer of the wait before it,
                // and one that arms its next timer after the clock was moved waits for a time the clock has not reached.
                if (Sent.Count == sent && Silence.HasTimerDueIn(MasterSilence.DefaultInterval))
                {
                    Silence.Advance(MasterSilence.DefaultInterval);
                    Silence.DeliverDueTimers();
                }

                return IsToldOfTheEnd || Sent.Count > sent;
            }, "The master gave no sign of life.");
            ExpectNotToldOfTheEnd();
        }

        Assert.False((reply ?? _reply).HasContinued, "The reply was recorded before the test let it go.");
        Assert.False(writing.IsCompleted, "The write ended before its reply was recorded.");
    }

    public void ExpectNotToldOfTheEnd() => Assert.False(IsToldOfTheEnd,
        "The master told its child that it has ended, and so that every write without a reply did not run, while a write it had decided had no reply recorded.");

    public void LetTheReplyGo() => _reply.Release();

    // The master cannot record the held reply either, and has no other to take its place.
    public void LoseTheReply()
    {
        _record.FailAt(1);
        _reply.Release();
    }

    // The child has every reply of its master and then its end, which the master tells once.
    public async Task ExpectToldOfTheEndLastAsync(int held = 1)
    {
        await Returning.AwayAsync(Child, LatticeStatusReasonEnum.MasterClosed);
        await ConnectionProbe.NoneAsync(Master);
        Assert.Equal(FrameKindEnum.Closed, Sent[^1].Kind);
        Assert.Single(Sent, frame => frame.Kind == FrameKindEnum.Closed);
        Assert.Equal(held, Volatile.Read(ref _held));
    }

    public async ValueTask DisposeAsync()
    {
        _reply.Release();
        NextReply.Release();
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

        // Also after a lost reply: its write has left the barrier, and the close of the master ends.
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
            BeforeFaultNotification = () => BeforeFaultNotification?.Invoke(),
            BeforeForwardedReply = HoldOnceArmed,
            BeforeReplyRecord = _record.Reach,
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
            var reply = Interlocked.Increment(ref _held) == 1 ? _reply : NextReply;
            reply.Hold();
        }
    }
}
