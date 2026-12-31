using System.Net.Sockets;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.FailureCaptures;

// The captures of the tests for a failure that a shortage of the machine may explain, each stated with a
// failure a test can cause, so that a capture cannot rot unseen: on every platform the tests run on, the
// failure keeps the code and the message of the engine and adds a line in which every part of the state
// of the system was read (TestSupport.Diagnostics.SystemState).
// - A master whose socket the system refuses (ListenFailure), with an address in use: the error of the
//   socket.
// - A child whose master does not answer it (ListenFailure): what the master has of it, or that no master the
//   tests know listens at the address; and, when its connect was refused, the error of the socket as well.
// - A write through a child that the child did not apply within its SynchronizationTimeout
//   (ApplicationWait), with the application of the child suspended: the committed position, and the
//   position the child has applied.
// - The same write through a child that waits beyond the bound (ReplicationNodes.ChildWaitingBeyondTheBound),
//   whose wait the bound the test gives it ends, with the application of the child suspended: the
//   TimeoutException of the bound, and the position the child has applied. The child cannot apply the
//   write while it is suspended, so the bound of 100 ms always ends the wait first.
public sealed class FailureCaptureTests
{
    private static readonly TimeSpan ShortBound = TimeSpan.FromMilliseconds(100);

    // At least one thread of the pool runs while a test does.
    private const string Pool = @"the pool has [1-9]\d* threads and \d+ items waiting for one, and one waited at most \d+\.\d s, until \d\d:\d\d:\d\d UTC";

    [Fact]
    public async Task Master_a_test_cannot_open_because_the_system_refused_its_socket_says_what_the_system_had_left()
    {
        using var other = new TcpListener(LoopbackAddresses.Next(), 0);
        SystemPort.Ask(other.Start);
        var address = new Uri($"lattice://{other.LocalEndpoint}");

        var exception = await Assert.ThrowsAsync<LatticeException>(() => ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, address));

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, exception.Error);
        var original = Assert.IsType<LatticeException>(exception.InnerException);
        Assert.StartsWith(original.Message, exception.Message, StringComparison.Ordinal);
        Assert.Matches(@" The socket error is AddressAlreadyInUse \(native \d+\)\. ", exception.Message);
        ExpectStateOfTheSystem(exception.Message);
    }

    [Fact]
    public async Task Child_a_test_cannot_open_says_what_its_master_has_of_it_and_what_the_system_had_left()
    {
        var time = new ControlledTime();
        using var reply = new HeldMasterSend(FrameKindEnum.HelloReply);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime(), BeforeMasterSend = reply.WaitAsync });
        var opening = ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.ShortOpenTimeout), new EngineTestInputs { DeliveryTime = time });
        await reply.EnteredAsync();

        await time.AdvanceOnceArmedAsync(ReplicationNodes.ShortOpenTimeout, ReplicationNodes.ShortOpenTimeout);
        var exception = await Assert.ThrowsAsync<LatticeException>(() => opening);

        // The held send keeps the connection on the master; a close waits for it.
        reply.Dispose();

        Assert.Equal(LatticeErrorEnum.Unavailable, exception.Error);
        var original = Assert.IsType<LatticeException>(exception.InnerException);
        Assert.StartsWith(original.Message, exception.Message, StringComparison.Ordinal);
        Assert.Contains($" Its master at {master.ListenUri} is Ready. Read after the failure, when a child whose open has ended may be gone already, it has 1 connections of children: "
            + "0 before a turn to load or its memory, 1 in a load and 0 past it. 0 wait for a turn, and 1 of ", exception.Message, StringComparison.Ordinal);
        Assert.Matches(@" turns are held\. Their buffers hold [1-9]\d* bytes, and [1-9]\d* of [1-9]\d* bytes of the memory of the master are charged\. ", exception.Message);
        ExpectStateOfTheSystem(exception.Message);
    }

    [Fact]
    public async Task Child_a_test_cannot_open_at_an_address_where_the_tests_opened_no_master_says_so()
    {
        using var port = new ClosedPort();

        var exception = await Assert.ThrowsAsync<LatticeException>(
            () => ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildOptions(port.Address, ShortBound), new EngineTestInputs()));

        Assert.Equal(LatticeErrorEnum.Unavailable, exception.Error);
        Assert.Contains($" No master the tests know listens at {port.Address}: ", exception.Message, StringComparison.Ordinal);
        ExpectStateOfTheSystem(exception.Message);
    }

    [Fact]
    public async Task Child_a_test_cannot_open_because_its_connect_was_refused_says_the_error_of_the_socket_and_what_is_known_of_its_master()
    {
        using var port = new ClosedPort();
        var time = new ControlledTime();
        var options = ReplicationNodes.ChildOptions(port.Address, ReplicationNodes.ShortOpenTimeout);
        var opening = ReplicationNodes.OpenChildAsync(options, new EngineTestInputs { DeliveryTime = time });

        await time.AdvanceOnceArmedAsync(options.ShortestReconnectPause, ReplicationNodes.ShortOpenTimeout);
        var exception = await Assert.ThrowsAsync<LatticeException>(() => opening);

        Assert.Equal(LatticeErrorEnum.Unavailable, exception.Error);
        Assert.Matches(@" The socket error is ConnectionRefused \(native \d+\)\. ", exception.Message);
        Assert.Contains($" No master the tests know listens at {port.Address}: ", exception.Message, StringComparison.Ordinal);
        ExpectStateOfTheSystem(exception.Message);
    }

    [Fact]
    public async Task Master_that_has_closed_is_not_known_at_its_address_any_more()
    {
        var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var address = master.ListenUri!;
        await master.DisposeAsync();

        var told = await ListeningMasters.DescribeAsync(address);

        Assert.StartsWith($"No master the tests know listens at {address}: ", told, StringComparison.Ordinal);
        Assert.EndsWith("or its master has closed.", told, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_of_a_child_that_the_bound_of_the_test_ends_says_how_the_pool_stood_at_the_bound_and_what_its_master_has_of_it()
    {
        var opening = BoundedWait.ForAsync(new TaskCompletionSource().Task, "The open of the child", ShortBound);

        var exception = await Assert.ThrowsAsync<TimeoutException>(
            () => ListenFailure.ExplainChildAsync(opening, () => Task.FromResult("Its master has nothing of it.")));

        var original = Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Matches($@"^The open of the child did not end within the bound of 00:00:00\.1000000\. At the bound: {Pool}\.$", original.Message);
        Assert.StartsWith($"{original.Message} Its master has nothing of it. The state of the system ", exception.Message, StringComparison.Ordinal);
        ExpectStateOfTheSystem(exception.Message);
    }

    [Fact]
    public async Task Write_through_a_child_that_the_child_did_not_apply_in_time_says_where_the_child_is_and_what_the_system_had_left()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(
            new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Role = LatticeRoleEnum.Child,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                MasterUri = master.ListenUri,
                SynchronizationTimeout = ShortBound,
            },
            new EngineTestInputs());
        var applied = child.Position;
        using var suspension = child.SuspendApplying();

        var writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
        var exception = await Assert.ThrowsAsync<LatticeException>(() => ApplicationWait.WithCaptureAsync(writing.WaitAsync(Bound), child));

        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, exception.Error);
        var original = Assert.IsType<LatticeException>(exception.InnerException);
        Assert.NotNull(exception.CommittedPosition);
        Assert.Equal(original.CommittedPosition, exception.CommittedPosition);
        Assert.StartsWith(original.Message, exception.Message, StringComparison.Ordinal);
        Assert.Contains($" The child has applied position {applied}. ", exception.Message, StringComparison.Ordinal);
        ExpectStateOfTheSystem(exception.Message);
    }

    [Fact]
    public async Task Write_through_a_child_waiting_beyond_the_bound_whose_wait_the_bound_of_the_test_ends_says_where_the_child_is_and_what_the_system_had_left()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(master.ListenUri!), new EngineTestInputs());
        var applied = child.Position;
        Task<LatticeWriteResult> writing;

        using (child.SuspendApplying())
        {
            writing = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
            var exception = await Assert.ThrowsAsync<TimeoutException>(() => ApplicationWait.WithCaptureAsync(writing.WaitAsync(ShortBound), child));

            var original = Assert.IsType<TimeoutException>(exception.InnerException);
            Assert.StartsWith(original.Message, exception.Message, StringComparison.Ordinal);
            Assert.Contains($" The child has applied position {applied}. ", exception.Message, StringComparison.Ordinal);
            ExpectStateOfTheSystem(exception.Message);
        }

        // Once the child applies again, the write it waited for returns.
        Assert.True((await writing.WaitAsync(Bound)).Changed);
    }

    // Every part of the state of the system was read: the limit, the handles and threads of this process
    // and the listeners of the machine are never zero while a test runs.
    private static void ExpectStateOfTheSystem(string message)
    {
        Assert.Matches(@" The state of the system after the failure: commit charge \d+ of [1-9]\d* MiB; available physical memory \d+ MiB; ", message);
        Assert.Matches(@"this process holds [1-9]\d* handles and [1-9]\d* threads; ", message);
        Assert.Matches($" threads; {Pool}; the machine ", message);
        Assert.Matches(@"the machine has [1-9]\d* TCP listeners and \d+ TCP connections\.$", message);
    }
}
