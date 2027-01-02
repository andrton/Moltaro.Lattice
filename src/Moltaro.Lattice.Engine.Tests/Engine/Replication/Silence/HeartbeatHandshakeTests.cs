using System.Buffers;
using System.Buffers.Binary;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

public sealed class HeartbeatHandshakeTests
{
    // A child that is cut off learns of its loss before its master hands its locks on: it waits two thirds of what its
    // master waits.
    [Fact]
    public async Task By_default_a_child_waits_twenty_seconds_for_its_master_and_a_master_thirty_for_each_child()
    {
        Assert.Null(new LatticeDatabaseOptions().PeerSilenceTimeout);
        var silence = new ControlledTime();
        var childSilence = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema,
            new EngineTestInputs { ChildSilenceTime = childSilence });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address,
            new EngineTestInputs { SilenceTime = silence });

        Assert.Equal(6_666, ReadInterval(relay.FromChild[0]));
        Assert.Equal(10_000, ReadInterval(relay.FromMaster[0]));
        await Eventually.HoldsAsync(() => silence.HasTimerDueIn(TimeSpan.FromSeconds(20)), "The child does not wait 20 seconds for its master.");
        await Eventually.HoldsAsync(() => childSilence.HasTimerDueIn(TimeSpan.FromSeconds(30)), "The master does not wait 30 seconds for its child.");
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
                PeerSilenceTimeout = TimeSpan.FromTicks(ticks),
            };
            ExpectInvalid(Assert.Throws<LatticeException>(options.Validate));
            ExpectInvalid(await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(options).AsTask().WaitAsync(Bound)));
        }

        static void ExpectInvalid(LatticeException failure)
        {
            Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
            Assert.Contains(nameof(LatticeDatabaseOptions.PeerSilenceTimeout), failure.Message);
        }
    }

    [Theory]
    [InlineData(30_000, 1)]
    [InlineData(30_001, 1)]
    [InlineData(89_999, 2)]
    [InlineData(90_000, 3)]
    [InlineData(TimeSpan.TicksPerDay - 1, 28_799_999)]
    [InlineData(TimeSpan.TicksPerDay, 28_800_000)]
    public async Task The_child_requests_one_third_of_its_timeout_in_whole_milliseconds(long ticks, int milliseconds)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        var timeout = TimeSpan.FromTicks(ticks);
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = relay.Address,
            PeerSilenceTimeout = timeout,
        };
        options.Validate();
        var time = new ControlledTime();
        await using var child = await ReplicationNodes.OpenChildAsync(options, new EngineTestInputs { SilenceTime = time });
        await AwaitReceiveAsync(time);
        Assert.Equal(milliseconds, ReadInterval(relay.FromChild[0]));
        var original = child.Position;
        time.Advance(timeout - Tick);
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
        time.Advance(Tick);
        Assert.Equal(1, time.DeliverDueTimers());
        await ExpectLossAsync(child, time, original);
    }

    // The Hello and the HelloReply carry the current protocol version. The child has a timeout of its own.
    [Theory]
    [InlineData(30_000, 1)]
    [InlineData(30_001, 1)]
    [InlineData(89_999, 2)]
    [InlineData(30 * TimeSpan.TicksPerSecond, 10_000)]
    [InlineData(TimeSpan.TicksPerDay - 1, 28_799_999)]
    [InlineData(TimeSpan.TicksPerDay, 28_800_000)]
    public async Task The_master_requests_one_third_of_its_timeout_in_whole_milliseconds_from_every_child(long ticks, int milliseconds)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(ChildSilence.MasterOptions(PieceSchema.Schema, TimeSpan.FromTicks(ticks)),
            new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildSilence.ChildOptions(relay.Address, TimeSpan.FromSeconds(12)),
            new EngineTestInputs { Time = new StillTime() });

        Assert.Equal(milliseconds, ReadInterval(relay.FromMaster[0]));
        Assert.Equal(4_000, ReadInterval(relay.FromChild[0]));
        Assert.Equal(8, relay.FromMaster[0].ProtocolVersion);
        Assert.Equal(8, relay.FromChild[0].ProtocolVersion);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(28_800_001)]
    public async Task A_child_refuses_a_reply_whose_interval_no_master_can_ask_for(int interval)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var relay = FrameRelay.Start(master.ListenUri!, frame => [WithReplyInterval(frame, interval)]);
        await using var child = LatticeDatabase.Create(ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound));

        var error = await Assert.ThrowsAsync<LatticeException>(() => child.OpenAsync().AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(28_800_000)]
    public async Task A_child_takes_the_shortest_and_the_longest_interval_a_master_can_ask_for(int interval)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame => [WithReplyInterval(frame, interval)]);

        // On the time of the machine, whose timers alone refuse an interval too long for them.
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { ChildSilenceTime = TimeProvider.System });

        Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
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
        Assert.Equal(DefaultInterval.TotalMilliseconds, handshake.Child.HeartbeatIntervalMilliseconds);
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

    [Fact]
    public async Task The_master_rejects_the_header_of_another_protocol_version()
    {
        await using var master = await ReplicationNodes.OpenPatientMasterAsync(PieceSchema.Schema);
        var handshake = await Handshake.RecordAsync(master);
        using var peer = await Peer.ConnectAsync(master.ListenUri!);

        await peer.SendAsync(handshake.Hello.WithProtocolVersion(1));

        Assert.Empty(await peer.ReceiveUntilTheEndAsync().WaitAsync(Bound));
        await NothingRegistered.ExpectAsync(master, 100);
    }

    [Theory]
    [InlineData("old version")]
    [InlineData("before load end")]
    [InlineData("before readiness")]
    public async Task A_bad_reply_or_a_premature_heartbeat_fails_the_open(string damage)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema,
            new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind == FrameKindEnum.HelloReply && damage == "old version")
            {
                return [frame.WithProtocolVersion(1)];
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
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound), new EngineTestInputs { Time = new StillTime() });
        var error = await Assert.ThrowsAsync<LatticeException>(() => child.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
    }

    private static int ReadInterval(WireFrame frame)
    {
        Assert.Equal(172, frame.Payload.Length);
        return BinaryPrimitives.ReadInt32LittleEndian(frame.Payload.AsSpan(72));
    }

    private static WireFrame WithReplyInterval(WireFrame frame, int interval)
    {
        if (frame.Kind != FrameKindEnum.HelloReply)
        {
            return frame;
        }

        var body = frame.Payload;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(72), interval);
        return frame.WithPayload(body);
    }
}
