using System.Buffers.Binary;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// The line of leaderships that the HelloReply of a master carries to its child (docs/decisions/session-consistency.md):
// from its first wait the child decides on a position as its master does, except that it waits where the master knows
// that there is no such leadership.
public sealed class LeadershipLineTests
{
    // No entry is the line of a MemoryOnly master, one that of a new store, and 1,000 the longest. The master has written
    // under the last leadership of each.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(LongestLine)]
    public async Task A_child_takes_every_leadership_up_to_its_end_and_refuses_the_next_position_as_its_master_does(int entries)
    {
        var store = entries > 1 ? (await LedByAsync(entries - 1)).Store : new ControlledProvider();
        await using var master = entries == 0
            ? await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() })
            : await OpenMasterAsync(store, time: new StillTime());
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(entries + 1, 8)).AsTask().WaitAsync(TestWait.Bound);
        var waits = new ControlledTime();
        await using var child = await OpenChildAsync(master, waits);
        var line = store.HeadAtOpen.Leaderships.ToArray();
        Assert.Equal(entries, line.Length);

        var (history, last) = (master.Position.History, master.Position.Sequence);
        foreach (var node in new[] { master, child })
        {
            // What lies before the first entry is leadership 0, and it ends where the first entry starts.
            var number = 0L;
            foreach (var next in line)
            {
                ExpectApplied(node, new LatticePosition(history, number, next.StartSequence));
                ExpectRefusedAtOnce(node, new LatticePosition(history, number, next.StartSequence + 1));
                number = next.Number;
            }

            ExpectApplied(node, new LatticePosition(history, number, last));
        }

        var unknown = new LatticePosition(history, long.MaxValue, last);
        ExpectRefusedAtOnce(master, unknown);
        await ExpectDeadlineAsync(child, waits, unknown);
    }

    // A relay exchanges the numbers, or the starts, of the first two entries of the line on its way to the child.
    [Theory]
    [InlineData("numbers")]
    [InlineData("starts")]
    public async Task A_child_refuses_a_line_that_does_not_ascend(string exchanged)
    {
        var (store, _) = await LedByAsync(2);
        await using var master = await OpenMasterAsync(store);
        var line = store.HeadAtOpen.Leaderships.ToArray();
        var carried = false;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != FrameKindEnum.HelloReply)
            {
                return [frame];
            }

            var payload = frame.Payload;
            carried = TryExchange(payload, line[0], line[1], exchanged == "numbers");
            return [frame.WithPayload(payload)];
        });
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound), new EngineTestInputs());

        var refused = await Record.ExceptionAsync(() => BoundedWait.ForAsync(child.OpenAsync().AsTask(), "The open of the child"));

        Assert.True(carried, "The HelloReply does not carry the leaderships of the store.");
        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(refused).Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
    }

    // The payload carries an entry as 16 bytes, its number and its start, little-endian as every number of the protocol.
    private static bool TryExchange(Span<byte> payload, LatticePersistenceLeadership first, LatticePersistenceLeadership second, bool numbers)
    {
        var (firstAt, secondAt) = (payload.IndexOf(BytesOf(first)), payload.IndexOf(BytesOf(second)));
        if (firstAt < 0 || secondAt < 0)
        {
            return false;
        }

        BytesOf(numbers ? first with { Number = second.Number } : first with { StartSequence = second.StartSequence }).CopyTo(payload[firstAt..]);
        BytesOf(numbers ? second with { Number = first.Number } : second with { StartSequence = first.StartSequence }).CopyTo(payload[secondAt..]);
        return true;
    }

    private static byte[] BytesOf(LatticePersistenceLeadership leadership)
    {
        var bytes = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, leadership.Number);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), leadership.StartSequence);
        return bytes;
    }
}
