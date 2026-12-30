using System.Buffers.Binary;
using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Forwarding;

// The correlated reply has one outcome for every command, including no-ops, in the order
// submitted. It is checked before it permits success (decisions/mutation-commands.md).
public sealed class UpdateBitmapTests
{
    // The large bitmap needs Protocol.MaxDataPayload * 8 + 1 commands, about 524,000, the fewest that take
    // more than one reply frame, and the master decodes and executes them all before it replies. Its
    // commit took 4.3 to 5.8 s at rest in a Release build on an x64 workstation; in a suite run beside three
    // others, the process paused by the garbage collector most of the time, it took 45 s, and once more than
    // the minute of TestWait.Bound. A commit that hangs still fails the test. The child's SlowPeerTimeout, the
    // deadline of a write it forwards, is the same bound: at its default of 30 s a slow commit ended in
    // IndeterminateOutcome before the bound.
    private static readonly TimeSpan LargeCommitBound = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task A_large_bitmap_uses_multiple_reply_frames_and_keeps_every_bit_in_request_order()
    {
        // The operation clock of the master stands still: a new operation ID is admitted only in its generation
        // or the next (docs/design/operation-retry-protocol.md), which a commit as slow as above can outlast.
        await using var master = await ReplicationNodes.OpenMasterAsync(UpdateSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await master.Set<UpdateItem>().InsertAsync(UpdateSchema.Item("ada"));
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = relay.Address,
            SynchronizationTimeout = Bound,
            SlowPeerTimeout = LargeCommitBound,
        }, new EngineTestInputs { Time = new StillTime() });
        var update = child.Set("Item").CreateUpdate("ada");
        var count = Protocol.MaxDataPayload * 8 + 1;
        var commands = new LatticeCommandResult[count];
        commands[0] = update.SetAdd("Tags", "first");
        for (var index = 1; index < count - 1; index++)
        {
            commands[index] = update.SetRemove("Tags", "");
        }

        commands[^1] = update.SetAdd("Tags", "last");
        var started = Stopwatch.GetTimestamp();
        var commit = update.CommitAsync().AsTask();
        await BoundedWait.ForAsync(commit, "The commit of the large bitmap", LargeCommitBound, () =>
            $"{relay.FromMaster.Count(frame => frame.Kind == ForwardPayload.WriteReply)} WriteReply frames from the master, " +
            $"{relay.FromChild.Sum(frame => (long)frame.Bytes.Length)} bytes in whole frames from the child, the master at {master.Position}");
        TestContext.Current.TestOutputHelper?.WriteLine($"The commit of the large bitmap took {Stopwatch.GetElapsedTime(started)}.");
        var result = await commit;
        Assert.True(result.Changed);
        Assert.True(commands[0].Changed);
        Assert.True(commands[^1].Changed);
        for (var index = 1; index < count - 1; index++)
        {
            Assert.False(commands[index].Changed);
        }

        var frames = relay.FromMaster.ToList();
        var reply = frames.Where(frame => frame.Kind == ForwardPayload.WriteReply).ToArray();
        Assert.True(reply.Length > 1);
        Assert.All(reply, frame => Assert.Equal(reply[0].CorrelationId, frame.CorrelationId));
        Assert.True(frames.FindLastIndex(frame => frame.Kind == ForwardPayload.WriteReply) <
            frames.FindIndex(frame => frame.Kind == FrameKindEnum.Transaction));

        var offset = ForwardPayload.Result(result.Position, changed: true).Length;
        var body = ForwardPayload.BodyOf(reply);
        Assert.Equal((uint)count, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(offset)));
        Assert.Equal(offset + sizeof(uint) + ((count + 7) / 8), body.Length);
        Assert.Equal(1, body[offset + sizeof(uint)]);
        Assert.Equal(1, body[^1]);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("same bitmap length")]
    [InlineData("padding")]
    [InlineData("length")]
    [InlineData("extra framed byte")]
    [InlineData("aggregate")]
    public async Task A_malformed_correlated_bitmap_ends_the_connection_and_exposes_no_command_outcome(string damage)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(UpdateSchema.Schema);
        await master.Set<UpdateItem>().InsertAsync(UpdateSchema.Item("ada"));
        var previous = master.Position;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != ForwardPayload.WriteReply)
            {
                return [frame];
            }

            var offset = ForwardPayload.Result(previous, changed: true).Length;
            var body = ForwardPayload.BodyOf([frame]);
            if (damage == "count")
            {
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset), uint.MaxValue);
            }
            else if (damage == "same bitmap length")
            {
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset), 2);
            }
            else if (damage == "padding")
            {
                body[^1] |= 0x80;
            }
            else if (damage == "aggregate")
            {
                body[offset - 1] = 0;
            }
            else if (damage == "extra framed byte")
            {
                body = [.. body, 0];
            }

            return ForwardPayload.Frames(ForwardPayload.WriteReply, frame.CorrelationId, frame.StreamSequence, body,
                announcedLength: damage == "length" ? (ulong)body.Length + 1 : null);
        });
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address);
        var update = child.Set("Item").CreateUpdate("ada");
        var changed = update.SetAdd("Tags", "friend");
        var error = await Assert.ThrowsAsync<LatticeException>(() => update.CommitAsync().AsTask().WaitAsync(Bound));
        await relay.ChildEndedAsync();

        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, error.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
        Assert.Equal(previous, child.Position);
        Assert.Throws<InvalidOperationException>(() => changed.Changed);
    }
}
