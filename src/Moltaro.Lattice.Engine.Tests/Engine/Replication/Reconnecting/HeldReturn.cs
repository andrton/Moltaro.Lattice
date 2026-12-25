using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A child that loses its master and returns, held at one moment in between until the test releases it. The master holds
// piece 1, and writes piece 2 during the loss, which is the change the child lacks.
internal sealed class HeldReturn : IAsyncDisposable
{
    private readonly ReturnPhaseEnum _phase;

    private readonly HeldEngineCallback _lost = new();

    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private HeldReturn(ReturnPhaseEnum phase)
    {
        _phase = phase;
    }

    public EngineDatabase Master { get; private set; } = null!;

    public EngineDatabase Child { get; private set; } = null!;

    public ReturningLink Link { get; private set; } = null!;

    public static async Task<HeldReturn> OpenAsync(ReturnPhaseEnum phase, Action<ChildSender, ForwardedCall>? beforeAdmission = null)
    {
        var held = new HeldReturn(phase);
        try
        {
            held.Master = await OpenMasterAsync();
            await InsertAsync(held.Master, 1);
            held.Link = ReturningLink.Start(held.Master.ListenUri!);
            held.Link.FromChild = (pass, frame) => held.PassAsync(pass, frame, ReturnPhaseEnum.Asking, FrameKindEnum.Hello);
            held.Link.FromMaster = (pass, frame) => frame.Kind == FrameKindEnum.HelloReply
                ? held.PassAsync(pass, frame, ReturnPhaseEnum.Answered, FrameKindEnum.HelloReply)
                : held.PassAsync(pass, frame, ReturnPhaseEnum.CatchingUp, FrameKindEnum.Transaction);
            held.Child = await OpenChildAsync(held.Link,
                new EngineTestInputs { AfterMasterLost = held._lost.Hold, BeforeChildWriteAdmission = beforeAdmission });
            return held;
        }
        catch
        {
            await held.DisposeAsync();
            throw;
        }
    }

    // Ends the connection, writes the change the child lacks, and lets the child go on to the phase. Returns what the
    // write of the change returned.
    public async Task<LatticeWriteResult> LoseAsync()
    {
        Link.Cut(refusing: _phase == ReturnPhaseEnum.Pausing);
        await _lost.ReachedAsync();
        var missed = await InsertAsync(Master, 2);
        if (_phase == ReturnPhaseEnum.Lost)
        {
            return missed;
        }

        _lost.Release();
        switch (_phase)
        {
            case ReturnPhaseEnum.Pausing:
                await Link.AttemptAsync(4);
                break;
            case ReturnPhaseEnum.Back:
                await ReturnedAsync(missed);
                break;
            default:
                await Link.PassAsync(2);
                await BoundedWait.ForAsync(_reached.Task, $"The way of the child to the phase {_phase}");
                break;
        }

        return missed;
    }

    // Lets the child go on, and waits until it follows again and has the change it lacked.
    public async Task<LinkPass> ReturnAsync(LatticeWriteResult missed)
    {
        _lost.Release();
        _released.TrySetResult();
        Link.Refusing = false;
        return await ReturnedAsync(missed);
    }

    public async ValueTask DisposeAsync()
    {
        _lost.Release();
        _released.TrySetResult();
        if (Child is not null)
        {
            await Child.DisposeAsync();
        }

        if (Link is not null)
        {
            await Link.DisposeAsync();
        }

        if (Master is not null)
        {
            await Master.DisposeAsync();
        }
    }

    private async Task<LinkPass> ReturnedAsync(LatticeWriteResult missed)
    {
        // A request of the test may already have taken the child further.
        var pass = await ResumedAsync(Child, Link);
        await Eventually.HoldsAsync(() => Child.Position.Sequence >= missed.Position.Sequence, "The child did not apply the change it lacked.");
        return pass;
    }

    // Holds the first frame of the kind on the second connection, in the phase that begins with it.
    private async ValueTask<WireFrame?> PassAsync(LinkPass pass, WireFrame frame, ReturnPhaseEnum phase, FrameKindEnum kind)
    {
        if (pass.Number == 2 && _phase == phase && frame.Kind == kind && !_released.Task.IsCompleted)
        {
            _reached.TrySetResult();
            await _released.Task;
        }

        return frame;
    }
}
