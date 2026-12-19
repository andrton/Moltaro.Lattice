using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// A child becomes Ready only from a master of its own LatticeDatabaseOptions.DatabaseName, compared whole and as
// given. A master of another name ends the open at once with InvalidConfiguration, the address and both names in
// the message: the child loads nothing, and the master spends no turn, capture or schema on it. A test relay in
// front of the master shows what the child received (FrameRelay).
public sealed class DatabaseNameTests
{
    // The open timeout of every child here: an open that ends within the bound of the tests was ended by a refusal.
    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    public static TheoryData<string> SameNames => [TestOptions.DatabaseName, DatabaseNames.Longest('a')];

    public static TheoryData<string, string> NamesThatDiffer => new()
    {
        { DatabaseNames.Longest('a'), DatabaseNames.Longest('b') },
        { TestOptions.DatabaseName, TestOptions.DatabaseName + "2" },
        { TestOptions.DatabaseName + "2", TestOptions.DatabaseName },
    };

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task A_child_given_the_address_of_a_master_of_another_database_is_refused_at_once_and_receives_only_its_HelloReply()
    {
        var capturesAtSend = new ConcurrentQueue<int>();
        EngineDatabase? sender = null;
        var inputs = new EngineTestInputs
        {
            BeforeMasterSend = (_, _) =>
            {
                capturesAtSend.Enqueue(sender!.Counters.ActiveCaptures);
                return ValueTask.CompletedTask;
            },
        };
        await using var orders = await OpenMasterAsync(TestOptions.DatabaseName);
        await using var billing = await OpenMasterAsync(DatabaseNames.Other, inputs);
        sender = billing;
        await Pieces.InsertAsync(orders, 1, 2, dataBytes: 16);
        await Pieces.InsertAsync(billing, 1, 3, dataBytes: 16);
        var position = billing.Position;
        var pieces = Ids(billing);
        await using var relay = FrameRelay.Start(billing.ListenUri!);
        await using var child = EngineDatabase.Create(ChildOptions(TestOptions.DatabaseName, relay.Address), new EngineTestInputs());

        var failure = await RefusedAsync(child);

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        Assert.Contains(relay.Address.Authority, failure.Message, StringComparison.Ordinal);
        DatabaseNames.ExpectBoth(failure.Message, DatabaseNames.Other, TestOptions.DatabaseName);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);

        await relay.ChildEndedAsync();
        Assert.Equal(FrameKindEnum.HelloReply, Assert.Single(relay.FromMaster).Kind);
        Assert.NotEmpty(capturesAtSend);
        Assert.All(capturesAtSend, captures => Assert.Equal(0, captures));
        Assert.Equal(position, billing.Position);
        Assert.Equal(pieces, Ids(billing));
        await NothingRegistered.ExpectAsync(billing, 100);
    }

    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task A_child_of_another_database_is_refused_at_once_without_Waiting_while_the_turn_of_its_master_is_held()
    {
        await using var billing = await OpenMasterAsync(DatabaseNames.Other);
        await Pieces.InsertBeyondALinkAsync(billing);
        await using var link = HeldLink.Start(billing.ListenUri!);
        await using var holder = EngineDatabase.Create(ChildOptions(DatabaseNames.Other, link.Address), new EngineTestInputs());
        var holding = holder.OpenAsync().AsTask();
        await link.HeldAsync();
        await using var relay = FrameRelay.Start(billing.ListenUri!);
        await using var child = EngineDatabase.Create(ChildOptions(TestOptions.DatabaseName, relay.Address), new EngineTestInputs());

        var failure = await RefusedAsync(child);

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        Assert.Contains(relay.Address.Authority, failure.Message, StringComparison.Ordinal);
        DatabaseNames.ExpectBoth(failure.Message, DatabaseNames.Other, TestOptions.DatabaseName);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);

        await relay.ChildEndedAsync();
        Assert.Equal(FrameKindEnum.HelloReply, Assert.Single(relay.FromMaster).Kind);
        Assert.Equal(0, billing.LoadTurns!.Waiting);

        link.Release();
        await BoundedWait.ForAsync(holding, "The open of the child that held the turn");
        Pieces.ExpectSameAt(billing, holder);
    }

    [Theory]
    [MemberData(nameof(SameNames))]
    public async Task A_child_and_its_master_of_the_same_name_open_Ready(string databaseName)
    {
        await using var master = await OpenMasterAsync(databaseName);
        await Pieces.InsertAsync(master, 1, 3, dataBytes: 16);

        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(databaseName, master.ListenUri!), new EngineTestInputs());

        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
        Pieces.ExpectSameAt(master, child);
    }

    [Theory(Skip = NotBuiltYet.Reason)]
    [MemberData(nameof(NamesThatDiffer))]
    public async Task A_child_is_refused_by_a_master_whose_name_differs_from_its_own_anywhere(string masterName, string childName)
    {
        await using var master = await OpenMasterAsync(masterName);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = EngineDatabase.Create(ChildOptions(childName, relay.Address), new EngineTestInputs());

        var failure = await RefusedAsync(child);

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        Assert.Contains(relay.Address.Authority, failure.Message, StringComparison.Ordinal);
        DatabaseNames.ExpectBoth(failure.Message, masterName, childName);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
    }

    // Create validates the options and returns no instance, so the child never connects.
    [Fact]
    public async Task A_child_whose_name_breaks_the_rule_is_refused_by_Validate_before_any_connection()
    {
        await using var master = await OpenMasterAsync(TestOptions.DatabaseName);
        var options = ChildOptions("Orders", master.ListenUri!);

        var failure = Assert.Throws<LatticeException>(() => LatticeDatabase.Create(options));

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        Assert.Equal(Assert.Throws<LatticeException>(options.Validate).Message, failure.Message);
        await NothingRegistered.ExpectAsync(master, 100);
    }

    [Fact]
    public async Task A_new_child_opens_Ready_from_a_MemoryOnly_master_of_its_name_opened_again_with_a_new_identity_and_history()
    {
        HelloBody closed;
        await using (var first = await OpenMasterAsync(TestOptions.DatabaseName))
        {
            await Pieces.InsertAsync(first, 1, 2, dataBytes: 16);
            closed = (await Handshake.RecordAsync(first)).Master;
        }

        await using var master = await OpenMasterAsync(TestOptions.DatabaseName);
        await Pieces.InsertAsync(master, 1, 3, dataBytes: 16);
        var opened = (await Handshake.RecordAsync(master)).Master;
        Assert.NotEqual(closed.DatabaseId, opened.DatabaseId);
        Assert.NotEqual(closed.History, opened.History);

        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(TestOptions.DatabaseName, master.ListenUri!), new EngineTestInputs());

        Pieces.ExpectSameAt(master, child);
    }

    // A MemoryOnly master of PieceSchema of the name given, on loopback, with one turn of loading, which a test
    // holds with the load of one child. Neither a held load nor a waiting child ends by a timeout of the master.
    private static async Task<EngineDatabase> OpenMasterAsync(string databaseName, EngineTestInputs? inputs = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = databaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = MasterAndChild.Loopback,
            ConcurrentChildLoadLimit = 1,
            OpenTimeout = ReplicationNodes.BeyondTheBound,
            SlowPeerTimeout = ReplicationNodes.BeyondTheBound,
        }, inputs ?? new EngineTestInputs());

        await ListenFailure.ExplainAsync(BoundedWait.ForAsync(master.OpenAsync().AsTask(), "The open of the master"));
        return master;
    }

    private static LatticeDatabaseOptions ChildOptions(string databaseName, Uri masterUri) => new()
    {
        DatabaseName = databaseName,
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = masterUri,
        OpenTimeout = OneDay,
        SynchronizationTimeout = Bound,
    };

    private static Task<LatticeException> RefusedAsync(EngineDatabase child) =>
        Assert.ThrowsAsync<LatticeException>(() => BoundedWait.ForAsync(child.OpenAsync().AsTask(), "The open of the child"));

    private static long[] Ids(EngineDatabase master) => [.. master.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order()];
}
