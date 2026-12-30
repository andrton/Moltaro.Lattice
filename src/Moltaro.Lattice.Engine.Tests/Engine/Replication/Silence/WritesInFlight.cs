using System.Net.Sockets;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// A ready child with two forwarded writes in flight, on a relay that drops every WriteReply: the first is held in its
// send and the second waits behind it. With the final byte, the send takes all but the last byte and the send of that
// byte is held at its admission; without it, the send is held and then reports every byte sent without forwarding any.
// A master timeout is held at its publication until Release.
internal sealed class WritesInFlight : IAsyncDisposable
{
    private readonly bool _finalByte;
    private readonly ManualResetEventSlim _release = new();
    private FrameRelay? _relay;
    private int _attempts;

    private WritesInFlight(bool finalByte) => _finalByte = finalByte;

    // The clock of the child's silence, and the clock of its forwarded calls, whose deadlines do not come due with it.
    public ControlledTime Time { get; } = new();
    public ControlledTime Delivery { get; } = new();

    public TaskCompletionSource Frozen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public HeldEngineCallback Held { get; } = new();
    public List<ForwardedCall> Calls { get; } = [];
    public TaskCompletionSource Retry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Attempts => Volatile.Read(ref _attempts);

    public EngineDatabase Master { get; private set; } = null!;
    public EngineDatabase Child { get; private set; } = null!;
    public LatticePosition Original { get; private set; }
    public Task First { get; private set; } = null!;
    public Task Queued { get; private set; } = null!;

    public static async Task<WritesInFlight> StartAsync(bool finalByte)
    {
        var writes = new WritesInFlight(finalByte);
        try
        {
            await writes.OpenAsync();
            return writes;
        }
        catch
        {
            await writes.DisposeAsync();
            throw;
        }
    }

    // Lets the held send and the held master timeout go on, also when a test has failed.
    public void Release()
    {
        _release.Set();
        Held.Release();
    }

    public async ValueTask DisposeAsync()
    {
        Release();
        if (Child is not null)
        {
            await Child.DisposeAsync().AsTask().WaitAsync(Bound);
        }

        if (_relay is not null)
        {
            await _relay.DisposeAsync();
        }

        if (Master is not null)
        {
            await Master.DisposeAsync().AsTask().WaitAsync(Bound);
        }

        Held.Dispose();
        _release.Dispose();
    }

    private async Task OpenAsync()
    {
        Master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        _relay = FrameRelay.Start(Master.ListenUri!, frame =>
            frame.Kind == FrameKindEnum.WriteReply ? [] : [frame]);
        Child = await ReplicationNodes.OpenChildAsync(Options(_relay.Address), new EngineTestInputs
        {
            SilenceTime = Time,
            DeliveryTime = Delivery,
            BeforeChildWriteAdmission = (_, call) => Calls.Add(call),
            ChildSocketSend = SendAsync,
            BeforeChildSendAdmission = bytes =>
            {
                if (bytes.Length == 1)
                {
                    Retry.TrySetResult();
                    Held.Hold();
                }
            },
            AfterMasterTimeout = token =>
            {
                using var cancellation = token.Register(_release.Set);
                Frozen.TrySetResult();
                _release.Wait(Bound);
            },
        });
        await AwaitReceiveAsync(Time);
        Original = Child.Position;
        var pieces = Child.Set<PieceSchema.Piece>();
        First = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        await Held.ReachedAsync(First);
        Queued = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
        Assert.Equal(1, Child.GetLocalStatus().QueuedWrites);
        Assert.Equal(1, Delivery.ArmedTimers);
    }

    private async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (bytes.Length != 1 && !WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == FrameKindEnum.WriteRequest))
        {
            return await socket.SendAsync(bytes, SocketFlags.None, token);
        }

        Interlocked.Increment(ref _attempts);
        if (_finalByte)
        {
            await LoopbackLink.SendAsync(socket, bytes[..^1], token);
            return bytes.Length - 1;
        }

        // Report completion without forwarding this request. A socket's
        // successful count leaves delivery possible even on a silent link.
        await Held.HoldAsync().WaitAsync(token);
        return bytes.Length;
    }
}
