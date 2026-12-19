using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

public sealed class HeartbeatHandshakeTests
{
    [Fact]
    public void A_child_by_default_allows_thirty_seconds_for_a_complete_frame()
    {
        Assert.Equal(DefaultTimeout, new LatticeDatabaseOptions().MasterSilenceTimeout);
        Assert.Equal(8, (int)LatticeStatusReasonEnum.MasterTimeout);
        Assert.Equal(13, (int)FrameKindEnum.Heartbeat);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_roles_refuse_invalid_silence_timeouts_at_validation_and_opening(bool child)
    {
        foreach (var ticks in new[] { long.MinValue, 0, 29_999, TimeSpan.TicksPerDay + 1, long.MaxValue })
        {
            var options = new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Role = child ? LatticeRoleEnum.Child : LatticeRoleEnum.Master,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                Schema = child ? null : PieceSchema.Schema,
                MasterUri = child ? new Uri("lattice://127.0.0.1:1") : null,
                MasterSilenceTimeout = TimeSpan.FromTicks(ticks),
            };
            ExpectInvalid(Assert.Throws<LatticeException>(options.Validate));
            ExpectInvalid(await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(options).AsTask().WaitAsync(Bound)));
        }

        static void ExpectInvalid(LatticeException failure)
        {
            Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
            Assert.Contains(nameof(LatticeDatabaseOptions.MasterSilenceTimeout), failure.Message);
        }
    }

    // The Hello and the HelloReply carry the current protocol version.
    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData(30_000, 1)]
    [InlineData(30_001, 1)]
    [InlineData(89_999, 2)]
    [InlineData(90_000, 3)]
    [InlineData(TimeSpan.TicksPerDay - 1, 28_799_999)]
    [InlineData(TimeSpan.TicksPerDay, 28_800_000)]
    public async Task The_child_requests_one_third_of_its_timeout_in_whole_milliseconds_and_the_master_sends_zero(long ticks, int milliseconds)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { SilenceTime = new ControlledTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var timeout = TimeSpan.FromTicks(ticks);
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = relay.Address,
            MasterSilenceTimeout = timeout,
        };
        options.Validate();
        var time = new ControlledTime();
        await using var child = await ReplicationNodes.OpenChildAsync(options, new EngineTestInputs { SilenceTime = time });
        await AwaitReceiveAsync(time);
        Assert.Equal(milliseconds, ReadInterval(relay.FromChild[0]));
        Assert.Equal(0, ReadInterval(relay.FromMaster[0]));
        var original = child.Position;
        time.Advance(timeout - TimeSpan.FromTicks(1));
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(1, time.DeliverDueTimers());
        await ExpectLossAsync(child, time, original);

        static int ReadInterval(WireFrame frame)
        {
            Assert.Equal(5, frame.ProtocolVersion);
            Assert.Equal(140, frame.Payload.Length);
            return BinaryPrimitives.ReadInt32LittleEndian(frame.Payload.AsSpan(72));
        }
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(28_800_001, false)]
    [InlineData(0, true)]
    public async Task An_invalid_interval_is_refused_before_registration_and_does_not_hide_a_wrong_role(int interval, bool wrongRole)
    {
        await using var master = await ReplicationNodes.OpenPatientMasterAsync(PieceSchema.Schema);
        var handshake = await Handshake.RecordAsync(master);
        Assert.Equal(10_000, handshake.Child.HeartbeatIntervalMilliseconds);
        using var peer = await Peer.ConnectAsync(master.ListenUri!);
        await peer.SendAsync(handshake.HelloWith(handshake.Child with
        {
            Role = wrongRole ? LatticeRoleEnum.Master : LatticeRoleEnum.Child,
            HeartbeatIntervalMilliseconds = interval,
        }));
        var refusal = Assert.Single(await peer.ReceiveUntilTheEndAsync().WaitAsync(Bound));
        Assert.Equal(FrameKindEnum.Refuse, refusal.Kind);
        Assert.Equal(wrongRole ? RefuseReasonEnum.Role : RefuseReasonEnum.Format,
            FrameCodec.ReadRefuseBody(new ReadOnlySequence<byte>(refusal.Payload)));
        await NothingRegistered.ExpectAsync(master, 100);
    }

    [Theory]
    [InlineData("old version")]
    [InlineData("wrong direction")]
    public async Task The_master_rejects_an_old_header_or_a_heartbeat_from_a_child(string damage)
    {
        await using var master = await ReplicationNodes.OpenPatientMasterAsync(PieceSchema.Schema);
        var handshake = await Handshake.RecordAsync(master);
        using var peer = await Peer.ConnectAsync(master.ListenUri!);
        if (damage == "old version")
        {
            await peer.SendAsync(handshake.Hello.WithProtocolVersion(1));
        }
        else
        {
            await peer.SendAsync(handshake.Hello);
            await peer.ReceiveUntilAsync(frame => frame.Kind == FrameKindEnum.LoadEnd);
            await peer.SendAsync(Heartbeat(peer.NextStreamSequence));
        }

        Assert.Empty(await peer.ReceiveUntilTheEndAsync().WaitAsync(Bound));
        await NothingRegistered.ExpectAsync(master, 100);
    }

    [Theory]
    [InlineData("reply interval")]
    [InlineData("old version")]
    [InlineData("before load end")]
    [InlineData("before readiness")]
    public async Task A_bad_reply_or_a_premature_heartbeat_fails_the_open(string damage)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema,
            new EngineTestInputs { SilenceTime = new ControlledTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind == FrameKindEnum.HelloReply && damage == "old version")
            {
                return [frame.WithProtocolVersion(1)];
            }

            if (frame.Kind == FrameKindEnum.HelloReply && damage == "reply interval")
            {
                var body = frame.Payload;
                BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(72), 1);
                return [frame.WithPayload(body)];
            }

            if (frame.Kind == FrameKindEnum.LoadEnd)
            {
                if (damage == "before load end")
                {
                    return [Heartbeat(frame.StreamSequence)];
                }

                if (damage == "before readiness")
                {
                    var body = frame.Payload;
                    BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(8), master.Position.Sequence + 1);
                    return [frame.WithPayload(body), Heartbeat(frame.StreamSequence + 1)];
                }
            }

            return [frame];
        });
        await using var child = LatticeDatabase.Create(ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound));
        var error = await Assert.ThrowsAsync<LatticeException>(() => child.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
    }
}
