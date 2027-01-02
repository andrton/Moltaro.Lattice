using System.Net.Sockets;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A socket can deliver the final byte before the sender resumes. Only a
// successful short count observed before the outcome can exclude delivery.
public sealed class ForwardingSendTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("lost completion")]
    [InlineData("short count after expiry")]
    [InlineData("reply before failure")]
    [InlineData("failure without reply")]
    public async Task A_pending_final_send_is_possible_delivery_even_if_its_completion_fails_or_arrives_late(string end)
    {
        var time = new ControlledTime();
        using var startup = new HeldEngineCallback();
        using var held = new HeldEngineCallback();
        var allocator = new CountingNativeAllocator();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long body = 0;
        var shortSend = end == "short count after expiry";
        var seenReply = end == "reply before failure";
        var failSend = seenReply || end == "failure without reply";
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            !seenReply && frame.Kind is FrameKindEnum.WriteReply or FrameKindEnum.Transaction ? [] : [frame]);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeChildFollowing = startup.Hold,
            AfterMasterLost = () => lost.TrySetResult(),
            BeforeChildWriteAdmission = (_, call) => body = call.Request.BodyLength,
            ChildSocketSend = SendAsync,
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
        });

        Task<LatticeWriteResult> writing;
        using (startup)
        using (held)
        {
            // With work already queued, the sender can start its first send
            // inline before the follower has begun receiving replies.
            await startup.ReachedAsync();
            var idle = ExpectAtRest(child, allocator);
            writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            Assert.False(startup.HasContinued);
            startup.Release();

            await held.ReachedAsync();
            if (!shortSend)
            {
                await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.WriteReply),
                    "The master did not answer the completed request.");
                Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
            }

            if (seenReply)
            {
                var result = await writing.WaitAsync(Bound);
                Assert.Equal(master.Position, result.Position);
                Assert.Equal(child.Position, result.Position);
            }
            else if (!failSend)
            {
                time.Advance(Interval);
                Assert.Equal(1, time.DeliverDueTimers());
                await ExpectFailureAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
                Assert.False(child.FollowingTask!.IsCompleted);
                await lost.Task.WaitAsync(Bound);
                ExpectLiveRequest(child, idle.Charged, body);
            }

            Assert.False(held.HasContinued);
        }

        await ReplicationNodes.PausesAsync(child, time);
        if (!seenReply)
        {
            await ExpectFailureAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        }

        Assert.Equal(!shortSend, master.Set<PieceSchema.Piece>().Get(1L) is not null);
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "FrameConnection");

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (Request(bytes) is null)
            {
                return await socket.SendAsync(bytes, SocketFlags.None, token);
            }

            var sent = shortSend ? bytes[..^1] : bytes;
            await LoopbackLink.SendAsync(socket, sent, token);
            await held.HoldAsync();
            if (failSend)
            {
                throw new IOException("The socket did not report completion.");
            }

            return sent.Length;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_expired_link_admits_neither_the_last_byte_after_a_short_send_nor_a_younger_request(bool olderOutstanding)
    {
        var time = new ControlledTime();
        using var held = new HeldEngineCallback();
        var attempts = 0;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            frame.Kind is FrameKindEnum.WriteReply or FrameKindEnum.Transaction ? [] : [frame]);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeChildSendAdmission = bytes =>
            {
                if (olderOutstanding ? Request(bytes)?.CorrelationId == 2 : bytes.Length == 1)
                {
                    held.Hold();
                }
            },
            ChildSocketSend = SendAsync,
        });
        var pieces = child.Set<PieceSchema.Piece>();
        Task? older = null;
        if (olderOutstanding)
        {
            older = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.WriteReply),
                "The first write did not reach the master.");
            time.Advance(Interval / 2);
        }

        var writing = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
        using (held)
        {
            await held.ReachedAsync(writing);
            time.Advance(olderOutstanding ? Interval / 2 : Tick);
        }

        await ExpectFailureAsync(writing, LatticeErrorEnum.Unavailable);
        if (older is not null)
        {
            await ExpectFailureAsync(older, LatticeErrorEnum.IndeterminateOutcome);
            Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
        }

        await child.FollowingTask!.WaitAsync(Bound);
        Assert.Equal(1, attempts);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (Request(bytes) is null && bytes.Length != 1)
            {
                return await socket.SendAsync(bytes, SocketFlags.None, token);
            }

            attempts++;
            var sent = olderOutstanding || bytes.Length == 1 ? bytes : bytes[..^1];
            await LoopbackLink.SendAsync(socket, sent, token);
            if (!olderOutstanding)
            {
                time.Advance(Interval - Tick);
            }

            return sent.Length;
        }
    }

    [Theory]
    [InlineData("blocked remainder")]
    [InlineData("late final completion")]
    public async Task An_early_memory_refusal_stands_but_the_live_request_keeps_its_charge_and_deadline(string pause)
    {
        var time = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateCompletion = pause == "late final completion";
        using var held = new HeldEngineCallback();
        using var token = new CancellationTokenSource();
        ChildSender? sender = null;
        WeakReference? request = null;
        WeakReference? payload = null;
        long body = 0;
        var frames = 0;
        var expectedFrames = 0;
        ForwardedCall? next = null;
        await using var master = await OpenAsync(4L * Segment, new CountingNativeAllocator(), listen: true, delivery: new StillTime());
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(link.Address), new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            DeliveryTime = time,
            AfterMasterLost = () => lost.TrySetResult(),
            BeforeChildWriteAdmission = (queue, call) =>
            {
                if (sender is null)
                {
                    sender = queue;
                    body = call.Request.BodyLength;
                    expectedFrames = call.Request.FrameCount;
                    request = new WeakReference(call.Request);
                    payload = call.Request.WatchFirstPayload();
                }
                else
                {
                    next = call;
                }
            },
            ChildSocketSend = SendAsync,
        });

        var idle = ExpectAtRest(child, allocator).Charged;
        var pieces = child.Set<PieceSchema.Piece>();

        // A body announced above the MemoryLimit of the master is refused at its first frame.
        var writing = pieces.InsertAsync(PieceSchema.Of(1, 8, data: (int)(4L * Segment)), token.Token).AsTask();
        using (held)
        {
            await held.ReachedAsync();
            await RefusedAsync(writing, LatticeLimitEnum.Memory);
            Assert.True(body > 4L * Segment);
            output.WriteLine($"Child charge in bytes, idle {idle}, after refusal {child.Budget.Charged}, encoded body {body}.");
            Assert.Equal(1, time.ArmedTimers);
            if (!lateCompletion)
            {
                GC.Collect();
                Assert.True(request!.IsAlive);
                Assert.True(payload!.IsAlive);
                Assert.True(child.Budget.Charged >= idle + body);
            }

            time.Advance(Interval - Tick);
            Assert.Equal(0, time.DeliverDueTimers());
            var queued = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            Assert.Equal(1, sender!.QueuedCount);
            time.Advance(Tick);
            if (lateCompletion)
            {
                held.Release();
            }
            else
            {
                Assert.Equal(1, time.DeliverDueTimers());
            }

            await ExpectFailureAsync(queued, LatticeErrorEnum.Unavailable);
            Assert.Equal(0, sender.QueuedCount);
            Assert.Equal(0UL, next!.CorrelationId);
            if (!lateCompletion)
            {
                await lost.Task.WaitAsync(Bound);
                Assert.False(held.HasContinued);
                ExpectLiveRequest(child, idle, body);
            }
        }

        await ReplicationNodes.PausesAsync(child, time);
        await RefusedAsync(writing, LatticeLimitEnum.Memory);
        Assert.True(expectedFrames > 2);
        Assert.Equal(lateCompletion ? expectedFrames : 2, frames);
        Assert.Empty(master.Set<PieceSchema.Piece>().Enumerate());
        var settled = ExpectAtRest(child, allocator).Charged;
        output.WriteLine($"Child charge after the sender and follower stopped {settled} bytes.");
        Assert.True(settled < idle);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(request!.IsAlive);
        Assert.False(payload!.IsAlive);
        GC.KeepAlive(writing);
        GC.KeepAlive(token);

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            if (Request(bytes) is not { } frame)
            {
                return await socket.SendAsync(bytes, SocketFlags.None, cancellationToken);
            }

            frames++;
            if (!lateCompletion && frames == 2)
            {
                await held.HoldAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }

            await LoopbackLink.SendAsync(socket, bytes, cancellationToken);
            if (lateCompletion && frame.EndsABody)
            {
                await held.HoldAsync();
            }

            return bytes.Length;
        }
    }

    // AfterMasterLost follows the release of the receiver's scratch. While the
    // sender remains held, its encoded body must account for the entire excess
    // over the current inventory, including both connection buffers.
    private void ExpectLiveRequest(EngineDatabase child, long idle, long body)
    {
        var live = child.InspectHeld();
        var inventory = Inventory(live) + live.Headroom;
        output.WriteLine($"With the sender still held, idle {idle}, inventory and headroom {inventory}, removed {idle - inventory}, body {body}, charged {live.Charged}.");
        Assert.Equal(2, live.Arrays.Count(array => array.Owner == "FrameConnection"));
        Assert.DoesNotContain(live.Arrays, array => array.Owner == "BlockImport");
        Assert.True(body > 0);
        Assert.Equal(inventory + body, live.Charged);
    }

    // An Applied can share a send with the request.
    private static WireFrame? Request(ReadOnlyMemory<byte> bytes) =>
        WireFrame.TakeAll(bytes.Span).SingleOrDefault(frame => frame.Kind == FrameKindEnum.WriteRequest);
}
