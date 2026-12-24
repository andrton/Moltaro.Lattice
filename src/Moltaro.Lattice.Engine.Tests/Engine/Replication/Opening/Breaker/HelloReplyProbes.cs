using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening.Breaker;

// Probes against the HelloReply, whose length its sender chooses: a child reads the longest line whatever
// pieces the network makes of it, and whatever is wrong with a reply, the open of the child ends at once with an error of
// the engine and without the memory the reply asks for.
[Collection<WholeProcessAllocationCollection>]
public sealed class HelloReplyProbes(ITestOutputHelper output)
{
    private const int Damages = 150;

    // The header, the first entry of the line, one entry and one more byte, a prime, and a segment of a network.
    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(1_460)]
    [InlineData(4_093)]
    public async Task A_child_reads_the_longest_line_in_pieces_of_any_size(int piece)
    {
        var (store, first) = await LedByAsync(LongestLine - 1);
        await using var master = await OpenMasterAsync(store);
        await using var link = new LoopbackLink(master.ListenUri!, (from, to, token) => InPiecesAsync(from, to, piece, token));

        await using var child = await ReplicationNodes.OpenChildAsync(link.Address);

        ExpectApplied(child, first.Position);
        Assert.Equal(master.Position, child.Position);
        var written = await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(LongestLine, 8));
        Assert.Equal(written.Position, master.Position);
        ExpectApplied(child, written.Position);
    }

    // The check of each damaged reply is made again, so that the child has to refuse what the reply says and not its check.
    // A damage the child cannot tell from the truth lets it open. The open has an hour, so one that waited would fail the probe.
    [Fact]
    public async Task A_damaged_reply_ends_the_open_at_once_and_leaves_no_memory_whatever_it_says()
    {
        var seed = Environment.TickCount;
        output.WriteLine($"Seed {seed}");
        var random = new Random(seed);
        var (store, _) = await LedByAsync(20);
        await using var master = await OpenMasterAsync(store);
        var opened = 0;
        for (var round = 0; round < Damages; round++)
        {
            var kind = random.Next(6);
            await using var relay = FrameRelay.Start(master.ListenUri!, frame => frame.Kind == FrameKindEnum.HelloReply ? [Damaged(frame, kind, random)] : [frame]);
            var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound), new EngineTestInputs());
            var before = GC.GetTotalAllocatedBytes();

            var failure = await Record.ExceptionAsync(() => BoundedWait.ForAsync(child.OpenAsync().AsTask(), $"The open of the child given damage {kind} in round {round}"));

            var allocated = GC.GetTotalAllocatedBytes() - before;
            Assert.True(allocated < 16L * 1024 * 1024, $"Damage {kind} in round {round} made the process allocate {allocated} bytes.");
            if (failure is null)
            {
                opened++;
            }
            else
            {
                Assert.True(failure is LatticeException, $"Damage {kind} in round {round} ended the open with {failure}");
                Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
            }

            await child.DisposeAsync();
        }

        output.WriteLine($"{opened} of {Damages} damaged replies opened a child.");
        Assert.True(opened < Damages, "No damage was noticed.");
    }

    private static WireFrame Damaged(WireFrame frame, int kind, Random random)
    {
        var payload = frame.Payload;
        switch (kind)
        {
            // One more leadership than the longest line has.
            case 0:
                Array.Resize(ref payload, payload.Length + (LongestLine * 16));
                return frame.WithPayload(payload);

            // A length that ends inside an entry, or before the line.
            case 1:
                Array.Resize(ref payload, random.Next(payload.Length));
                return frame.WithPayload(payload);

            // A header that announces a body far beyond what follows.
            case 2:
                return frame.WithBodyLength((uint)random.Next(20_000, int.MaxValue));
            case 3:
                return frame.WithBodyLength(uint.MaxValue - (uint)random.Next(64));

            // Some bytes of the line, or of anything in the reply, are others.
            default:
                for (var count = random.Next(1, 4); count > 0; count--)
                {
                    payload[random.Next(kind == 4 ? payload.Length - 64 : 0, payload.Length)] ^= (byte)random.Next(1, 256);
                }

                return frame.WithPayload(payload);
        }
    }

    private static async Task InPiecesAsync(Socket from, Socket to, int piece, CancellationToken token)
    {
        to.NoDelay = true;
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await from.ReceiveAsync(buffer, SocketFlags.None, token);
            if (read == 0)
            {
                return;
            }

            for (var sent = 0; sent < read; sent += piece)
            {
                await LoopbackLink.SendAsync(to, buffer.AsMemory(sent, Math.Min(piece, read - sent)), token);
            }
        }
    }
}
