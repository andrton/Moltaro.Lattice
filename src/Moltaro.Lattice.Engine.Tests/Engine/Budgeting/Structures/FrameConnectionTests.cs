using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Structures;

// The buffers of a child's connection are charged once, when it is made (docs/design/storage-and-maintenance.md,
// "The memory budget"). Before one send, a child's sender adds an Applied and then a whole frame of a
// forwarded write (Engine.Child.Forwarding.ChildSender): the buffer of the frames to send holds both, so
// a send never asks the budget for more, and a full budget cannot end the connection of a ready child.
// The buffer never grows: a frame that does not fit beside what waits is refused, and nothing of it is
// added or charged.
public sealed class FrameConnectionTests
{
    [Fact]
    public void A_frame_that_does_not_fit_beside_what_waits_is_refused_and_charges_nothing()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var budget = new MemoryBudget();
        var connection = new FrameConnection(socket, budget);
        try
        {
            connection.Add(FrameKindEnum.Applied, 0, new byte[Protocol.AppliedPayloadSize]);
            connection.Add(FrameKindEnum.Applied, 0, new byte[Protocol.AppliedPayloadSize]);
            var charged = budget.Charged;
            var pending = connection.PendingBytes;

            Assert.False(connection.Fits(Protocol.MaxDataPayload));
            Assert.Throws<InvalidOperationException>(() =>
                connection.Add(FrameKindEnum.WriteRequest, Protocol.EndsABody, correlationId: 1, new byte[Protocol.MaxDataPayload]));
            Assert.Equal(charged, budget.Charged);
            Assert.Equal(pending, connection.PendingBytes);
        }
        finally
        {
            connection.ReleaseBacking();
        }
    }

    [Fact]
    public async Task A_connection_holds_an_Applied_and_a_full_request_frame_before_one_send_without_charging_its_budget_again()
    {
        using var listener = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(() => listener.Start(1));
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await SystemPort.AskAsync(() => socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint)).WaitAsync(Bound);
        using var peerSocket = await listener.AcceptSocketAsync().WaitAsync(Bound);

        var budget = new MemoryBudget();
        var connection = new FrameConnection(socket, budget);
        var peer = new FrameConnection(peerSocket, new MemoryBudget());
        try
        {
            budget.Open(budget.Charged);
            var charged = budget.Charged;

            connection.Add(FrameKindEnum.Applied, 0, new byte[Protocol.AppliedPayloadSize]);
            connection.Add(FrameKindEnum.WriteRequest, Protocol.EndsABody, correlationId: 1, new byte[Protocol.MaxDataPayload]);
            var sending = connection.SendAsync(CancellationToken.None).AsTask();

            var applied = await peer.ReceiveAsync(reading: null, CancellationToken.None).AsTask().WaitAsync(Bound);
            Assert.Equal(FrameKindEnum.Applied, applied.Kind);

            var request = await peer.ReceiveAsync(reading: null, CancellationToken.None).AsTask().WaitAsync(Bound);
            Assert.Equal(FrameKindEnum.WriteRequest, request.Kind);
            Assert.Equal(Protocol.MaxDataPayload, request.Payload.Length);

            await sending.WaitAsync(Bound);
            Assert.Equal(charged, budget.Charged);
        }
        finally
        {
            connection.ReleaseBacking();
            peer.ReleaseBacking();
        }
    }
}
