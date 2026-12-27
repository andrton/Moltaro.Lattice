using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The nodes of ReloadingNodes whose child has every load it asks for end with one failure, until the test mends it. The
// master answers and sends each load: the link or the memory of the child spoils it.
internal sealed class FailingLoads : IAsyncDisposable
{
    private readonly DefectiveAllocator _memory;

    private volatile Func<WireFrame, WireFrame?>? _spoil;

    private FailingLoads(ReloadingNodes nodes, DefectiveAllocator memory)
    {
        Nodes = nodes;
        _memory = memory;
        var pass = nodes.Link.FromMaster!;
        nodes.Link.FromMaster = async (over, frame) => await pass(over, frame) is { } passed ? Spoil(over, passed) : null;
    }

    public ReloadingNodes Nodes { get; }

    // Called with every frame of a load that the link has passed or spoiled.
    public Action? Passing { get; set; }

    // The child has loaded once and follows its master. Nothing fails yet.
    public static async Task<FailingLoads> OpenAsync()
    {
        var note = 0L;
        var memory = new DefectiveAllocator();
        var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup
        {
            Allocator = memory,
            DuringEachReload = master => ReloadSchema.WriteNoteAsync(master, Interlocked.Increment(ref note)),
        });
        return new FailingLoads(nodes, memory);
    }

    // The child has loaded once, needs a load again and has had the first one fail.
    public static async Task<FailingLoads> OpenAsync(LoadFailureEnum failure)
    {
        var loads = await OpenAsync();
        try
        {
            loads.Fail(failure);
            await loads.Nodes.LoseTooMuchAsync();
            await loads.FailedAsync();
            return loads;
        }
        catch
        {
            await loads.DisposeAsync();
            throw;
        }
    }

    // From now on every load ends so.
    public void Fail(LoadFailureEnum failure)
    {
        if (failure == LoadFailureEnum.DefectOfTheChild)
        {
            Fail(() => new InvalidOperationException("A defect of the child."));
            return;
        }

        _memory.Failure = null;
        _spoil = failure switch
        {
            LoadFailureEnum.DamagedFrame => frame => frame.Kind == FrameKindEnum.Blocks ? frame.WithDamagedCheck() : frame,
            LoadFailureEnum.MisplacedFrame => frame => frame.Kind == FrameKindEnum.Blocks ? frame.WithStreamSequence(frame.StreamSequence + 1) : frame,
            LoadFailureEnum.ShortSchema => frame => frame.Kind == FrameKindEnum.Schema ? Half(frame) : frame,
            LoadFailureEnum.ShortChange => frame => frame.Kind == FrameKindEnum.Transaction ? Half(frame) : frame,
            LoadFailureEnum.EndBeforeWhatWasShown => frame => frame.Kind == FrameKindEnum.LoadEnd ? AtTheBeginning(frame) : frame,
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "No such failure."),
        };
    }

    // From now on the memory of the child fails with what the test makes.
    public void Fail(Func<Exception> failure)
    {
        _spoil = null;
        _memory.Failure = failure;
    }

    // From now on the connection of every load is lost with the first of its entities.
    public void Lose() => _spoil = frame =>
    {
        if (frame.Kind != FrameKindEnum.Blocks)
        {
            return frame;
        }

        Nodes.Link.Passes[^1].Cut();
        return null;
    };

    // From now on the master says in every load that it closes, before the change that the child still lacks.
    public void Close() => _spoil = frame =>
        frame.Kind == FrameKindEnum.Transaction ? WireFrame.Make(FrameKindEnum.Closed, 0, 0, frame.StreamSequence, []) : frame;

    // The next load is good.
    public void Mend()
    {
        _spoil = null;
        _memory.Failure = null;
    }

    // The child has nothing and says that its load failed.
    public Task FailedAsync() => SaysAsync(LatticeStatusReasonEnum.ReloadFailed);

    // The child has nothing and says why.
    public Task SaysAsync(LatticeStatusReasonEnum reason) => Nodes.UntilAsync(
        () => Nodes.Says(LatticeDatabaseStateEnum.Connecting, LatticeConnectionStateEnum.Connecting, reason),
        () => $"The child whose loads fail does not say {reason}: {Nodes.Describe()}.");

    // A read is refused once the time of the reload is up, and carries this.
    public async Task<Exception?> RefusalAsync()
    {
        var reading = new EntryReads(Nodes.Child).Begin("get by class");
        Nodes.PassReadTime(new LatticeDatabaseOptions().ReloadReadTimeout);
        await ReloadingNodes.ExpectRefusedAsync([reading]);
        return reading.Exception!.InnerException!.InnerException;
    }

    public ValueTask DisposeAsync() => Nodes.DisposeAsync();

    private WireFrame? Spoil(LinkPass over, WireFrame frame)
    {
        if (over.Number == 1 || ReloadsOf.HelloOf(over).HoldsDatabase)
        {
            return frame;
        }

        Passing?.Invoke();
        return _spoil is { } spoil ? spoil(frame) : frame;
    }

    private static WireFrame Half(WireFrame frame) => frame.WithPayload(frame.Payload.AsSpan(0, frame.Payload.Length / 2));

    private static WireFrame AtTheBeginning(WireFrame frame)
    {
        var payload = frame.Payload;
        (LoadEndBody.Read(payload) with { CaptureStart = 1, Readiness = 1 }).WriteTo(payload);
        return frame.WithPayload(payload);
    }
}
