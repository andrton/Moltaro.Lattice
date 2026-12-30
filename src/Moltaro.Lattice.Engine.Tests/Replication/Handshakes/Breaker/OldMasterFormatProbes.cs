using System.Buffers;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Replication.Handshakes.Breaker;

// Probe of the breaker against "the common protocol version advances; a peer with the old format is refused"
// (docs/work/epic-1/sprints/s33f.md, "Contract of part 5", "Positions"), from the side of the child: a peer at
// the address of the master that replies to the Hello as a master of the wire format 9, before a write
// through a child stopped carrying a position, is refused by the child, whose open fails and names the format.
public sealed class OldMasterFormatProbes
{
    [Fact]
    public async Task Child_refuses_a_master_that_replies_with_the_wire_format_9_and_its_open_fails_naming_it()
    {
        using var listener = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(listener.Start);
        var address = new Uri($"lattice://{listener.LocalEndpoint}");
        var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(address), new EngineTestInputs());

        await using (child)
        {
            var opening = child.OpenAsync().AsTask();
            using var accepted = await listener.AcceptSocketAsync().WaitAsync(TestWait.Bound);
            await ReceiveFrameAsync(accepted);

            var current = HelloCheck.Of(Guid.NewGuid(), 1, PieceSchema.Schema.Fingerprint, LatticeRoleEnum.Master, 0, TestOptions.DatabaseName, LeadershipLine.Empty);
            var hello = current with { WireFormat = 9 };
            var body = new ArrayBufferWriter<byte>();
            FrameCodec.WriteHelloBody(body, hello);
            var frame = new ArrayBufferWriter<byte>();
            FrameCodec.Write(frame, FrameKindEnum.HelloReply, correlationId: 0, streamSequence: 1, body.WrittenSpan);
            await LoopbackLink.SendAsync(accepted, frame.WrittenMemory, CancellationToken.None);

            var failure = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(TestWait.Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.Contains("wire format 9", failure.Message, StringComparison.Ordinal);
            Assert.NotEqual(LatticeDatabaseStateEnum.Ready, child.State);
        }
    }

    // Reads the one frame the child sends first, its Hello, whole.
    private static async Task ReceiveFrameAsync(Socket socket)
    {
        var header = new byte[Protocol.HeaderSize];
        await ReceiveExactlyAsync(socket, header);
        var bodyLength = BitConverter.ToUInt32(header, 12);
        await ReceiveExactlyAsync(socket, new byte[bodyLength]);
    }

    private static async Task ReceiveExactlyAsync(Socket socket, byte[] buffer)
    {
        var received = 0;
        while (received < buffer.Length)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(received), SocketFlags.None).AsTask().WaitAsync(TestWait.Bound);
            Assert.NotEqual(0, read);
            received += read;
        }
    }
}
