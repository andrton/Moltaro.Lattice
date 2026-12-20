using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening.Breaker;

// Probes of the breaker against breaker targets 1 and 4 of docs/work/epic-1/sprints/s33h.md: a master spends no
// turn, memory of a load or capture on a child that names another database, also under a flood of such children
// and of peers that misbehave after the early reply, and no interleaving of the opens, the closes and the ports of
// two masters lets a child load from a master whose name differs.
public sealed class DatabaseNameProbes
{
    private const int Children = 24;

    private const int Rounds = 5;

    // The name of the children of a flood, which no master of any test has: a child that dials billing's address after
    // billing has freed its port is refused by any master another test opens there, as it is by billing.
    private const string Strangers = "strangers";

    // Many children of another name connect at once, again and again, while the one turn of the master is held: each
    // is refused at once, and the master is left with the connections, the line and the captures it had. The child
    // that holds the turn then loads, a child of the master's name loads after it, and once both have gone the master
    // holds no connection, no capture and no more charge than before any child. Its charge may be lower: a master
    // without children gives back 912 bytes a moment after the writes before the baseline. Then it closes with
    // children of another name in flight.
    [Fact]
    public async Task A_flood_of_children_of_another_name_leaves_nothing_on_a_master_whose_turn_is_held()
    {
        // Apart from 127.0.0.1 (ReplicationNodes.SeparateLoopback): the last flood dials this address after billing has
        // freed its port, where no listener of another test or process is.
        await using var billing = await OpenMasterAsync(DatabaseNames.Other, ReplicationNodes.SeparateLoopback());
        await Pieces.InsertBeyondALinkAsync(billing);
        var baseline = Held(billing);
        var link = HeldLink.Start(billing.ListenUri!);
        var holder = EngineDatabase.Create(ChildOptions(DatabaseNames.Other, link.Address, OneDay), new EngineTestInputs());
        var holding = holder.OpenAsync().AsTask();
        await link.HeldAsync();
        var before = Held(billing);

        for (var round = 0; round < Rounds; round++)
        {
            var outcomes = await Task.WhenAll(Enumerable.Range(0, Children).Select(_ => Task.Run(() => OpenChildAsync(billing.ListenUri!, OneDay))));

            Assert.All(outcomes, outcome => Assert.Equal((LatticeErrorEnum.InvalidConfiguration, LatticeDatabaseStateEnum.Closed), outcome));
        }

        await Eventually.HoldsAsync(() => Held(billing) is var held && held.ConnectionArrays == before.ConnectionArrays && held.Captures == before.Captures,
            $"The master holds {Held(billing)} after the flood and held {before} before it.");
        Assert.Equal(0, billing.LoadTurns!.Waiting);

        link.Release();
        await BoundedWait.ForAsync(holding, "The open of the child that held the turn");
        Pieces.ExpectSameAt(billing, holder);
        await using (var right = await ReplicationNodes.OpenChildAsync(ChildOptions(DatabaseNames.Other, billing.ListenUri!, OneDay), new EngineTestInputs()))
        {
            Pieces.ExpectSameAt(billing, right);
        }

        await holder.DisposeAsync();
        await link.DisposeAsync();
        await Eventually.HoldsAsync(() => Held(billing) is var held && held.ConnectionArrays == 0 && held.Captures == 0 && held.Charged <= baseline.Charged,
            $"Once its children have gone the master holds {Held(billing)} and held {baseline} before any child.");

        var address = billing.ListenUri!;
        var flood = Enumerable.Range(0, Children).Select(_ => Task.Run(() => OpenChildAsync(address, ReplicationNodes.ShortOpenTimeout))).ToArray();
        await BoundedWait.ForAsync(billing.DisposeAsync().AsTask(), "The close of the master during a flood of children of another name");
        var ended = await Task.WhenAll(flood).WaitAsync(Bound);

        Assert.All(ended, outcome => Assert.True(
            outcome.Error is LatticeErrorEnum.InvalidConfiguration or LatticeErrorEnum.Unavailable && outcome.State == LatticeDatabaseStateEnum.Closed,
            outcome.ToString()));
    }

    // A child of a flood dials billing's address until its open timeout ends, also after billing has closed and freed
    // its port; a master that another test opens there under the name tests give their masters refuses it as billing
    // does.
    [Fact]
    public async Task A_child_of_a_flood_that_reaches_a_master_of_another_test_at_the_freed_port_is_refused()
    {
        var billing = await OpenMasterAsync(DatabaseNames.Other, ReplicationNodes.SeparateLoopback());
        var address = billing.ListenUri!;
        await billing.DisposeAsync();

        await using var other = await OpenMasterAsync(TestOptions.DatabaseName, address);

        Assert.Equal((LatticeErrorEnum.InvalidConfiguration, LatticeDatabaseStateEnum.Closed), await OpenChildAsync(address, OneDay));
    }

    // A peer that sends more frames right behind its Hello of another name: the master ends the connection and holds
    // nothing for it, whatever the peer received.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_peer_of_another_name_that_sends_more_after_its_Hello_is_ended_and_leaves_nothing(bool apart)
    {
        await using var billing = await OpenMasterAsync(DatabaseNames.Other);
        await Pieces.InsertAsync(billing, 1, 2, dataBytes: 16);
        var hello = await ForeignHelloAsync(billing);
        var before = Held(billing);
        using var peer = await Peer.ConnectAsync(billing.ListenUri!);
        var applied = Peer.AppliedFrame(1, 2);

        if (apart)
        {
            await peer.SendAsync(hello);

            // The master may have ended the connection already: a send that finds it reset is what the probe expects.
            try
            {
                await peer.SendAsync(applied);
                await peer.SendAsync(Peer.AppliedFrame(2, 3));
            }
            catch (SocketException)
            {
            }
        }
        else
        {
            await peer.SendBytesAsync(new byte[][] { hello.Bytes, applied.Bytes }.SelectMany(bytes => bytes).ToArray(), completedFrames: 2);
        }

        var (frames, _) = await peer.ReceiveToTheEndAsync();

        Assert.All(frames, frame => Assert.Equal(FrameKindEnum.HelloReply, frame.Kind));
        await Eventually.HoldsAsync(() => Held(billing) == before, "The master still holds a connection for the peer.");
        await NothingRegistered.ExpectAsync(billing, 100);
    }

    // A peer that sends its Hello of another name and then neither reads nor ends its side: the master gives up the
    // connection without waiting for the peer, which finds the HelloReply and the end of the stream in order.
    [Fact]
    public async Task A_peer_of_another_name_that_keeps_its_socket_and_reads_nothing_does_not_hold_the_master()
    {
        await using var billing = await OpenMasterAsync(DatabaseNames.Other);
        await Pieces.InsertAsync(billing, 1, 2, dataBytes: 16);
        var hello = await ForeignHelloAsync(billing);
        var before = Held(billing);
        using var peer = await Peer.ConnectAsync(billing.ListenUri!);

        await peer.SendAsync(hello);

        await Eventually.HoldsAsync(() => Held(billing) == before, "The master holds the connection of a peer that reads nothing.");
        var (frames, inOrder) = await peer.ReceiveToTheEndAsync();
        Assert.Equal(FrameKindEnum.HelloReply, Assert.Single(frames).Kind);
        Assert.True(inOrder);
    }

    // A peer that ends its sending side right after its Hello of another name still receives the HelloReply alone and
    // the end in order.
    [Fact]
    public async Task A_peer_of_another_name_that_half_closes_after_its_Hello_receives_the_HelloReply_and_the_end_in_order()
    {
        await using var billing = await OpenMasterAsync(DatabaseNames.Other);
        var hello = await ForeignHelloAsync(billing);
        var before = Held(billing);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, billing.ListenUri!.Port)).WaitAsync(Bound);

        await socket.SendAsync(hello.Bytes).WaitAsync(Bound);
        socket.Shutdown(SocketShutdown.Send);

        var received = new List<byte>();
        var buffer = new byte[4096];
        int read;
        while ((read = await socket.ReceiveAsync(buffer.AsMemory()).AsTask().WaitAsync(Bound)) > 0)
        {
            received.AddRange(buffer.AsSpan(0, read));
        }

        Assert.Equal(FrameKindEnum.HelloReply, Assert.Single(WireFrame.TakeAll([.. received])).Kind);
        await Eventually.HoldsAsync(() => Held(billing) == before, "The master still holds a connection for the peer.");
    }

    // A child of orders waits in the line of its master for a turn; the master closes, and billing listens at the
    // same port before the child connects again. The child never loads from billing: its open ends with
    // InvalidConfiguration, and billing holds nothing for it. The same for a child that starts before any master listens.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_that_reaches_another_master_at_its_address_after_a_retry_is_refused_and_loads_nothing(bool waitedForATurn)
    {
        var host = ReplicationNodes.SeparateLoopback().Host;
        var address = new Uri($"lattice://{host}:{FreePort(host)}");
        EngineDatabase? orders = null;
        HeldLink? link = null;
        EngineDatabase? holder = null;
        Task? holding = null;
        if (waitedForATurn)
        {
            orders = await OpenMasterAsync(TestOptions.DatabaseName, address);
            await Pieces.InsertBeyondALinkAsync(orders);
            link = HeldLink.Start(address);
            holder = EngineDatabase.Create(ChildOptions(TestOptions.DatabaseName, link.Address, OneDay), new EngineTestInputs());
            holding = holder.OpenAsync().AsTask();
            await link.HeldAsync();
        }

        await using var child = EngineDatabase.Create(ChildOptions(TestOptions.DatabaseName, address, OneDay), new EngineTestInputs());
        var opening = child.OpenAsync().AsTask();
        if (orders is not null)
        {
            await Eventually.HoldsAsync(() => orders.LoadTurns!.Waiting == 1, "The child did not join the line of its master.");
            await orders.DisposeAsync();
            link!.Cut();
            await Assert.ThrowsAnyAsync<Exception>(() => holding!.WaitAsync(Bound));
            await holder!.DisposeAsync();
            await link.DisposeAsync();
        }

        Assert.False(opening.IsCompleted);
        await using var billing = await OpenMasterAsync(DatabaseNames.Other, address);
        await Pieces.InsertAsync(billing, 1, 3, dataBytes: 16);

        var failure = await Assert.ThrowsAsync<LatticeException>(() => BoundedWait.ForAsync(opening, "The open of the child"));

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        DatabaseNames.ExpectBoth(failure.Message, DatabaseNames.Other, TestOptions.DatabaseName);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        Assert.Null(child.Parts);
        await NothingRegistered.ExpectAsync(billing, 100);
    }

    // Nothing of a refused open keeps the child: once it is closed and let go, a full collection takes it. The
    // completion of the reset of its socket, which runs a moment after the close, may hold it until then, as it holds
    // a child that loaded and closed; so the collection is made again until it takes it, within the bound of these
    // tests.
    [Fact]
    public async Task A_child_refused_for_its_name_is_collected_once_it_is_let_go()
    {
        await using var billing = await OpenMasterAsync(DatabaseNames.Other);
        await Pieces.InsertAsync(billing, 1, 2, dataBytes: 16);

        var watched = await RefusedChildAsync(billing.ListenUri!);

        await Eventually.HoldsAsync(
            () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                return !watched.IsAlive;
            },
            "A closed child refused for its name is still reachable.");
    }

    // The child and its open, apart from the test, so that nothing of them stays on the stack of the test.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RefusedChildAsync(Uri address)
    {
        EngineDatabase? child = EngineDatabase.Create(ChildOptions(TestOptions.DatabaseName, address, OneDay), new EngineTestInputs());
        var failure = await Assert.ThrowsAsync<LatticeException>(() => BoundedWait.ForAsync(child.OpenAsync().AsTask(), "The open of the child"));
        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        await child.DisposeAsync();

        var watched = new WeakReference(child);
        child = null;
        return watched;
    }

    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    // What a master holds for its children: the arrays of its connections, its charge and its captures.
    private static (int ConnectionArrays, long Charged, int Captures) Held(EngineDatabase master)
    {
        var held = master.InspectHeld();

        return (held.Arrays.Count(array => array.Owner == nameof(FrameConnection)), held.Charged, master.Counters.ActiveCaptures);
    }

    // The Hello of a child named orders, as a child of that name sent it to a master of that name.
    private static async Task<WireFrame> ForeignHelloAsync(EngineDatabase billing)
    {
        await using var orders = await OpenMasterAsync(TestOptions.DatabaseName);
        var handshake = await Handshake.RecordSettledAsync(orders);
        Assert.NotEqual(billing.ListenUri, orders.ListenUri);
        return handshake.Hello;
    }

    private static async Task<(LatticeErrorEnum Error, LatticeDatabaseStateEnum State)> OpenChildAsync(Uri masterUri, TimeSpan openTimeout)
    {
        await using var child = EngineDatabase.Create(ChildOptions(Strangers, masterUri, openTimeout), new EngineTestInputs());
        var failure = await Assert.ThrowsAsync<LatticeException>(() => BoundedWait.ForAsync(child.OpenAsync().AsTask(), "The open of a child of another name"));
        return (failure.Error, child.State);
    }

    // A port free at the host now, a loopback address apart from 127.0.0.1 (ReplicationNodes.SeparateLoopback), so that a
    // socket of another test at 127.0.0.1 does not take it between the close of one master and the listen of the next.
    private static int FreePort(string host)
    {
        using var probe = new TcpListener(IPAddress.Parse(host), 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static async Task<EngineDatabase> OpenMasterAsync(string databaseName, Uri? listenUri = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = databaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = listenUri ?? MasterAndChild.Loopback,
            ConcurrentChildLoadLimit = 1,
            OpenTimeout = ReplicationNodes.BeyondTheBound,
            SlowPeerTimeout = ReplicationNodes.BeyondTheBound,
        }, new EngineTestInputs());

        await ListenFailure.ExplainAsync(BoundedWait.ForAsync(master.OpenAsync().AsTask(), "The open of the master"));
        return master;
    }

    private static LatticeDatabaseOptions ChildOptions(string databaseName, Uri masterUri, TimeSpan openTimeout) => new()
    {
        DatabaseName = databaseName,
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = masterUri,
        OpenTimeout = openTimeout,
        SynchronizationTimeout = Bound,
    };
}
