using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// Every send of a Ready child, a standalone Applied included, has a deadline of its SlowPeerTimeout on its
// clock of delivery, started again by each part of the send that the socket takes, as every wait of the
// engine is bounded (principle 9 of AGENTS.md): when it passes, the child is Disconnected with
// ConnectionLost and goes on serving its reads. A child with nothing to send stays connected however long it is idle. The socket of
// the child withholds the Applied of a write of the master (EngineTestInputs.ChildSocketSend).
public sealed class AppliedSendDeadlineTests
{
    [Fact]
    public async Task An_idle_child_with_nothing_to_send_stays_connected_beyond_its_SlowPeerTimeout()
    {
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs { DeliveryTime = time });
        await NothingToSendAsync(master);
        await ReplicationNodes.WaitForAcknowledgementAsync(master, time);

        time.Advance(2 * Interval);
        time.DeliverDueTimers();

        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
        await Eventually.AtAsync(child, master.Position);
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
    }

    [Fact]
    public async Task A_withheld_standalone_Applied_disconnects_the_child_at_its_SlowPeerTimeout_with_ConnectionLost_and_its_reads_go_on()
    {
        var time = new ControlledTime();
        using var withheld = new HeldEngineCallback();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = false;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(link.Address), new EngineTestInputs
        {
            DeliveryTime = time,
            AfterMasterLost = () => lost.TrySetResult(),
            ChildSocketSend = SendAsync,
        });
        await NothingToSendAsync(master);
        Volatile.Write(ref holding, true);

        using (withheld)
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
            await withheld.ReachedAsync();

            time.Advance(Interval - Tick);
            time.DeliverDueTimers();
            Assert.False(lost.Task.IsCompleted);
            Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);

            time.Advance(Tick);
            time.DeliverDueTimers();
            await lost.Task.WaitAsync(Bound);
        }

        await ExpectLostWithReadsAsync(child);

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (Volatile.Read(ref holding) && IsApplied(bytes))
            {
                await withheld.HoldAsync();
                return bytes.Length;
            }

            return await socket.SendAsync(bytes, SocketFlags.None, token);
        }
    }

    // The socket takes the first byte of the Applied one tick before the deadline, and then nothing more.
    [Fact]
    public async Task A_part_of_a_standalone_Applied_taken_by_the_socket_starts_its_SlowPeerTimeout_again()
    {
        var time = new ControlledTime();
        using var first = new HeldEngineCallback();
        using var rest = new HeldEngineCallback();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = false;
        var calls = 0;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(link.Address), new EngineTestInputs
        {
            DeliveryTime = time,
            AfterMasterLost = () => lost.TrySetResult(),
            ChildSocketSend = SendAsync,
        });
        await NothingToSendAsync(master);
        Volatile.Write(ref holding, true);

        using (first)
        using (rest)
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8));
            await first.ReachedAsync();

            time.Advance(Interval - Tick);
            time.DeliverDueTimers();
            first.Release();
            await rest.ReachedAsync();

            time.Advance(Interval - Tick);
            time.DeliverDueTimers();
            Assert.False(lost.Task.IsCompleted);
            Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);

            time.Advance(Tick);
            time.DeliverDueTimers();
            await lost.Task.WaitAsync(Bound);
        }

        await ExpectLostWithReadsAsync(child);

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (!Volatile.Read(ref holding))
            {
                return await socket.SendAsync(bytes, SocketFlags.None, token);
            }

            // The first send after the write is its Applied; the second, the rest of it.
            if (Interlocked.Increment(ref calls) == 1)
            {
                await first.HoldAsync();
                return await socket.SendAsync(bytes[..1], SocketFlags.None, token);
            }

            await rest.HoldAsync();
            return bytes.Length;
        }
    }

    // An empty master has nothing to wait for while the child's first Applied, of its load, may still be on its
    // way; once the master has the Applied of one write, the child has nothing left to send, and the next send
    // is the one the test means.
    private static async Task NothingToSendAsync(EngineDatabase master)
    {
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(9, name: 8));
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
    }

    private static bool IsApplied(ReadOnlyMemory<byte> bytes) =>
        WireFrame.TryTake(bytes.Span, out var frame) && frame.Kind == FrameKindEnum.Applied;

    private static async Task ExpectLostWithReadsAsync(EngineDatabase child)
    {
        await child.FollowingTask!.WaitAsync(Bound);
        var status = child.GetLocalStatus();

        Assert.Equal(LatticeDatabaseStateEnum.Ready, status.State);
        Assert.Equal(LatticeConnectionStateEnum.Disconnected, status.Connection);
        Assert.Equal(LatticeStatusReasonEnum.ConnectionLost, status.Reason);
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(1L));
    }
}
