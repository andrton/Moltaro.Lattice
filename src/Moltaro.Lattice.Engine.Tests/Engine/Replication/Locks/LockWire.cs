using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

internal static class LockWire
{
    public const FrameKindEnum Request = (FrameKindEnum)16;
    public const FrameKindEnum Reply = (FrameKindEnum)17;
    public const string Team = "department:42";
    public static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    // Applied can precede a lock request in the same send. Consume one
    // complete frame per hook call so that the next frame is inspected too.
    public static WireFrame FirstFrame(ReadOnlyMemory<byte> bytes)
    {
        Assert.True(WireFrame.TryTake(bytes.Span, out var frame));
        return frame;
    }

    public static async ValueTask<int> SendFrameAsync(Socket socket, WireFrame frame, CancellationToken token)
    {
        await LoopbackLink.SendAsync(socket, frame.Bytes, token);
        return frame.Bytes.Length;
    }

    public static async Task ErrorAsync(Task task, LatticeErrorEnum code)
    {
        var failure = await Assert.ThrowsAsync<LatticeException>(() => task.WaitAsync(Bound));
        Assert.Equal(code, failure.Error);
        Assert.False(string.IsNullOrWhiteSpace(failure.Message));
    }

    public static Task DisconnectedAsync(EngineDatabase child) =>
        Eventually.HoldsAsync(() => child.GetLocalStatus().Connection == LatticeConnectionStateEnum.Disconnected,
            "The child did not observe the end of its connection.");

    public static bool IsReply(WireFrame frame, LockReplyKindEnum kind) =>
        frame.Kind == Reply && LockCodec.ReadReply(frame.Payload, LeadershipLine.Empty).Kind == kind;

    // A frame that says nothing, in the place of one that a test withholds: the stream stays whole.
    public static WireFrame Heartbeat(WireFrame frame) => WireFrame.Make(FrameKindEnum.Heartbeat, 0, 0, frame.StreamSequence, []);

    // Each acquisition, cancellation and release has exactly one reply.
    public static bool AnsweredEveryRequest(FrameRelay relay) =>
        relay.FromMaster.Count(frame => frame.Kind == Reply) == relay.FromChild.Count(frame => frame.Kind == Request);

    public static void Advance(ControlledTime time, TimeSpan by)
    {
        time.Advance(by);
        time.DeliverDueTimers();
    }

    public static async Task<Task<ILatticeLockHandle>> QueueAsync(EngineDatabase child, ControlledTime masterTime,
        bool shared = false, CancellationToken cancellationToken = default)
    {
        var before = masterTime.ArmCount;
        var pending = shared
            ? child.Locks.AcquireSharedAsync(Team, Bound, cancellationToken).AsTask()
            : child.Locks.AcquireExclusiveAsync(Team, Bound, cancellationToken).AsTask();
        await Eventually.HoldsAsync(() => masterTime.ArmCount > before || pending.IsCompleted,
            "The master did not arm a contention wait.");
        Assert.False(pending.IsCompleted);
        return pending;
    }
}
