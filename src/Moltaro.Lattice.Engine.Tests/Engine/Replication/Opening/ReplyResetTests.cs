using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Child;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// A connection reset before the child has read its master's reply counts as a master not reached: the child
// connects again within its OpenTimeout and loads (Child.MasterConnector). A reset after the reply ends the open
// with Unavailable. A test that resets a held load waits until the child is Loading for this reason
// (Delivery.DeliverySendTests).
public sealed class ReplyResetTests
{
    [Fact]
    public async Task A_reset_before_the_child_has_read_its_masters_reply_counts_as_not_reached_and_its_next_connection_loads()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        using var front = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(front.Start);
        var address = new Uri($"lattice://{front.LocalEndpoint}");
        await using var child = LatticeDatabase.Create(ReplicationNodes.ChildOptions(address, ReplicationNodes.BeyondTheBound));
        var opening = child.OpenAsync().AsTask();

        // The first connection takes the child's Hello to the master, and keeps the master's reply from the child.
        using (var first = await front.AcceptSocketAsync().WaitAsync(Bound))
        using (var peer = await Peer.ConnectAsync(master.ListenUri!))
        {
            await peer.SendAsync(await ReceiveFrameAsync(first));
            var reply = await peer.ReceiveUntilAsync(_ => true);
            Assert.Equal(FrameKindEnum.HelloReply, reply[0].Kind);
            Assert.Equal(LatticeDatabaseStateEnum.Connecting, child.State);

            // A linger of zero makes the close a reset.
            first.LingerState = new LingerOption(true, 0);
            peer.Reset();
        }

        // The next connection passes both ways.
        using var next = await front.AcceptSocketAsync().WaitAsync(Bound);
        using var toMaster = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await SystemPort.AskAsync(() => toMaster.ConnectAsync(new IPEndPoint(IPAddress.Parse(master.ListenUri!.Host), master.ListenUri.Port))).WaitAsync(Bound);
        using var ending = new CancellationTokenSource();
        var copies = Task.WhenAll(LoopbackLink.CopyAsync(next, toMaster, ending.Token), LoopbackLink.CopyAsync(toMaster, next, ending.Token));

        await opening.WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
        Pieces.ExpectSame(master, child);

        await child.CloseAsync().AsTask().WaitAsync(Bound);
        await ending.CancelAsync();
        await Eventually.EndsAsync(copies);
    }

    [Fact]
    public async Task A_reset_after_the_child_has_read_its_masters_reply_ends_its_open_with_Unavailable()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertBeyondALinkAsync(master);
        await using var link = HeldLink.Start(master.ListenUri!);
        await using var child = LatticeDatabase.Create(ReplicationNodes.ChildOptions(link.Address, ReplicationNodes.BeyondTheBound));
        var opening = child.OpenAsync().AsTask();
        await link.HeldAsync();
        await Eventually.HoldsAsync(() => child.State == LatticeDatabaseStateEnum.Loading, "The child did not read the reply of its master.");

        // The link resets every later connection: a child that took this reset for a master not reached
        // would go on trying beyond the bound.
        link.Cut();

        var error = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
    }

    // The test holds the connection, so no garbage collection closes its socket in place of the open.
    [Fact]
    public async Task An_open_that_a_reset_ends_in_the_middle_of_its_load_has_closed_its_socket_and_released_its_receive_buffer_when_it_fails()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertBeyondALinkAsync(master);
        await using var link = HeldLink.Start(master.ListenUri!);
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(link.Address, ReplicationNodes.BeyondTheBound), new EngineTestInputs());
        var opening = child.OpenAsync().AsTask();
        await link.HeldAsync();
        await Eventually.HoldsAsync(() => child.State == LatticeDatabaseStateEnum.Loading, "The child did not read the reply of its master.");
        var connection = LinkOf(child)!.Connection;
        Assert.NotEmpty(connection.ReceiveArray);

        link.Cut();

        await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
        Assert.Throws<ObjectDisposedException>(() => connection.HoldsUnreceived);
        Assert.Empty(connection.ReceiveArray);
    }

    // The link of a child to its master, through its field.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_master")]
    private static extern ref MasterLink? LinkOf(EngineDatabase database);

    private static async Task<WireFrame> ReceiveFrameAsync(Socket socket)
    {
        var received = new List<byte>();
        var buffer = new byte[4096];

        while (true)
        {
            if (WireFrame.TryTake([.. received], out var frame))
            {
                return frame;
            }

            var read = await socket.ReceiveAsync(buffer, SocketFlags.None, CancellationToken.None).AsTask().WaitAsync(Bound);
            Assert.NotEqual(0, read);
            received.AddRange(buffer.AsSpan(0, read));
        }
    }
}
