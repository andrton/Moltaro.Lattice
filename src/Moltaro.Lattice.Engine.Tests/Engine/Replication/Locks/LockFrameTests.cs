using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.ReplicationNodes;
using static Moltaro.Lattice.Engine.Tests.Replication.Locks.LockCodecTests;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

public sealed class LockFrameTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Acquire_without_a_deadline_sends_the_childs_default_and_expires_on_the_masters_clock(bool shared)
    {
        var clock = new ControlledTime();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { OperationTime = clock });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var timeout = TimeSpan.FromSeconds(3);
        Assert.NotEqual(MasterOptions(PieceSchema.Schema, master.ListenUri!).LockAcquisitionTimeout, timeout);
        await using var child = await OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            MasterUri = relay.Address,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            LockAcquisitionTimeout = timeout,
        }, new EngineTestInputs { Time = new StillTime() });
        await using var owner = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var before = clock.ArmCount;
        var pending = shared
            ? child.Locks.AcquireSharedAsync(Team).AsTask()
            : child.Locks.AcquireExclusiveAsync(Team).AsTask();
        await Eventually.HoldsAsync(() => clock.ArmCount > before, "The master did not begin its contention wait.");
        var request = LockCodec.ReadRequest(Assert.Single(relay.FromChild, frame => frame.Kind == Request).Payload);
        Assert.Equal(shared ? LatticeLockModeEnum.Shared : LatticeLockModeEnum.Exclusive, request.Mode);
        Assert.Equal(timeout, request.Timeout);

        Advance(clock, timeout - Tick);
        Assert.False(pending.IsCompleted);
        Assert.DoesNotContain(relay.FromMaster, frame => frame.Kind == Reply);
        Advance(clock, Tick);
        await ErrorAsync(pending, LatticeErrorEnum.LockAcquisitionTimeout);
        var response = Assert.Single(relay.ToChild, frame => IsReply(frame, LockReplyKindEnum.Busy));
        Assert.Equal(request.Id, LockCodec.ReadReply(response.Payload, LeadershipLine.Empty).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_maximum_size_request_fits_a_frame_and_write_ids_stay_contiguous(bool supplementary)
    {
        await using var master = await OpenMasterAsync(PieceSchema.Schema);
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(relay.Address);
        var pieces = child.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 8));

        foreach (var size in new[] { NameBytes - 1, NameBytes })
        {
            var name = Name(size, supplementary);
            var held = await child.Locks.AcquireSharedAsync(name, Bound);
            var lost = held.LockLostToken;
            Assert.Equal(name, held.Name);
            Assert.Equal(LatticeLockModeEnum.Shared, held.Mode);
            Assert.Null(await master.Locks.TryAcquireExclusiveAsync(new string(name.AsSpan())));
            await using var different = await master.Locks.AcquireExclusiveAsync("b" + Name(size - 1, supplementary), TimeSpan.Zero);
            await Task.WhenAll(held.DisposeAsync().AsTask(), held.DisposeAsync().AsTask()).WaitAsync(Bound);
            Assert.False(lost.IsCancellationRequested);
        }

        Assert.Throws<ArgumentException>(() => { _ = child.Locks.TryAcquireSharedAsync(Name(NameBytes + 1, supplementary)); });
        await pieces.DeleteAsync(1L);
        await WaitForAcknowledgementAsync(master);
        var sent = relay.FromChild;
        Assert.Equal(new ulong[] { 1, 2 }, sent.Where(frame => frame.Kind == FrameKindEnum.WriteRequest)
            .Select(frame => frame.CorrelationId));

        var requests = sent.Where(frame => frame.Kind == Request).ToArray();
        var replies = relay.FromMaster.Where(frame => frame.Kind == Reply).ToArray();
        Assert.Equal(4, requests.Length);
        Assert.Equal(4, replies.Length);
        Assert.Equal(Protocol.MaxFrame - 1, requests[0].Bytes.Length);
        Assert.Equal(Protocol.MaxFrame, requests[2].Bytes.Length);
        foreach (var frame in requests.Concat(replies))
        {
            Assert.Equal(8, frame.ProtocolVersion);
            Assert.Equal(0U, frame.Flags);
            Assert.Equal(0UL, frame.CorrelationId);
        }

        for (var index = 0; index < requests.Length; index += 2)
        {
            var acquire = LockCodec.ReadRequest(requests[index].Payload);
            var grant = LockCodec.ReadReply(replies[index].Payload, LeadershipLine.Empty);
            Assert.Equal(LockRequestKindEnum.Acquire, acquire.Kind);
            Assert.Equal((ulong)(index / 2 + 1), acquire.Id);
            Assert.Equal(Name(NameBytes - 1 + index / 2, supplementary), acquire.Name);
            Assert.Equal(new LockRequest(LockRequestKindEnum.Release, acquire.Id),
                LockCodec.ReadRequest(requests[index + 1].Payload));
            Assert.Equal(LockReplyKindEnum.Granted, grant.Kind);
            Assert.Equal(acquire.Id, grant.Id);
            Assert.Equal(new LockReply(LockReplyKindEnum.Retired, acquire.Id),
                LockCodec.ReadReply(replies[index + 1].Payload, LeadershipLine.Empty));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_master_ends_the_link_on_a_lock_request_with_write_framing(bool flags)
    {
        var damaged = false;
        await using var master = await OpenMasterAsync(PieceSchema.Schema);

        // Behind a link the child stays without its master.
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var child = await OpenChildAsync(link.Address, new EngineTestInputs { ChildSocketSend = SendAsync });
        await WaitForAcknowledgementAsync(master);
        var holder = await child.Locks.AcquireExclusiveAsync(Team);
        var lost = holder.LockLostToken;
        Volatile.Write(ref damaged, true);
        await ErrorAsync(child.Locks.TryAcquireSharedAsync("other").AsTask(), LatticeErrorEnum.Unavailable);
        await DisconnectedAsync(child);
        Assert.True(lost.IsCancellationRequested);
        await using var next = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        await holder.DisposeAsync();

        ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            var frame = FirstFrame(bytes);
            if (Volatile.Read(ref damaged) && frame.Kind == Request)
            {
                frame = flags ? frame.WithFlags(1) : frame.WithCorrelationId(1);
            }

            return SendFrameAsync(socket, frame, token);
        }
    }

    [Theory]
    [InlineData("previous version")]
    [InlineData("nonzero flags")]
    [InlineData("write correlation")]
    [InlineData("truncated grant")]
    public async Task An_invalid_lock_reply_cannot_deliver_a_grant(string defect)
    {
        await using var master = await OpenMasterAsync(PieceSchema.Schema);
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != Reply)
            {
                return [frame];
            }

            return [defect switch
            {
                "previous version" => frame.WithProtocolVersion(3),
                "nonzero flags" => frame.WithFlags(1),
                "write correlation" => frame.WithCorrelationId(1),
                "truncated grant" => frame.WithPayload(frame.Payload[..^1]),
                _ => throw new ArgumentOutOfRangeException(nameof(defect)),
            }];
        });
        await using var child = await OpenChildAsync(relay.Address);
        await ErrorAsync(child.Locks.TryAcquireExclusiveAsync(Team).AsTask(), LatticeErrorEnum.Unavailable);
        await DisconnectedAsync(child);
        Assert.Single(relay.FromMaster, frame => IsReply(frame, LockReplyKindEnum.Granted));
        await using var next = await master.Locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
    }
}
