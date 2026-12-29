using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// Opens the masters and children of the tests of replication, through LatticeDatabase.Create or, with
// test inputs, through EngineDatabase.Create (exception X3, docs/work/exceptions.md); after the open a
// test uses the public interfaces. A master is MemoryOnly and accepts children on the loopback
// interface, at a port the system chooses (MasterAndChild.Loopback) unless the test gives the address;
// a child is given the address its master reports in its ListenUri. Either takes the inputs a test gives (EngineTestInputs),
// such as an allocator that counts the native memory or the seed of the hashes; inputs left empty are
// what an instance made without them uses. A master or a child whose socket the system refuses fails its
// open with the state of the system in the message (ListenFailure), an open that does not end within the
// bound of the tests, or within the bound a test gives the open of its child, says which open it was
// (BoundedWait), and a child its master did not let through says what the master has of it.
internal static class ReplicationNodes
{
    // An open timeout far beyond the bound of a wait of a test (TestWait.Bound): an open given it that ends
    // within the bound did not end because its time was up.
    public static readonly TimeSpan BeyondTheBound = TimeSpan.FromHours(1);

    // An open timeout short enough for a test to let it pass, and long enough that every wait of an open
    // that has to end within it, a connect, a Hello or the next frame of a load, does so on a machine
    // busy with other work as well. A timeout of 1 s ended a load whose frames arrived at most half a
    // second apart when the suite ran beside three other builds and suites.
    public static readonly TimeSpan ShortOpenTimeout = TimeSpan.FromSeconds(5);

    // A loopback address apart from 127.0.0.1, at a port the system chooses, for a test that listens again at
    // the port its master freed: a socket at another address, such as a master of another process at
    // 127.0.0.1, does not stand in the way of that listen, and 24 random bits keep two tests apart. It assumes
    // that every address of 127.0.0.0/8 is local, as on Windows and Linux, the hosts of CI and of the ARM64
    // runs; macOS configures only 127.0.0.1 by default.
    public static Uri SeparateLoopback() =>
        new($"lattice://127.{Random.Shared.Next(1, 255)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}:0");

    public static Task<EngineDatabase> OpenMasterAsync(LatticeSchema schema) =>
        OpenMasterAsync(schema, MasterAndChild.Loopback, new EngineTestInputs());

    public static Task<EngineDatabase> OpenMasterAsync(LatticeSchema schema, EngineTestInputs inputs) =>
        OpenMasterAsync(schema, MasterAndChild.Loopback, inputs);

    public static Task<EngineDatabase> OpenMasterAsync(LatticeSchema schema, Uri listenUri) =>
        OpenMasterAsync(schema, listenUri, new EngineTestInputs());

    public static Task<EngineDatabase> OpenMasterAsync(LatticeSchema schema, Uri listenUri, EngineTestInputs inputs) =>
        OpenMasterAsync(MasterOptions(schema, listenUri), inputs);

    public static async Task<EngineDatabase> OpenMasterAsync(LatticeDatabaseOptions options, EngineTestInputs inputs)
    {
        var master = EngineDatabase.Create(options, inputs);

        await OpenListeningAsync(master);
        return master;
    }

    // Opens a master a test made itself, as OpenMasterAsync does. The failed open of a child finds it by its address
    // (ListeningMasters).
    public static async Task OpenListeningAsync(EngineDatabase master)
    {
        await ListenFailure.ExplainAsync(BoundedWait.ForAsync(master.OpenAsync().AsTask(), "The open of the master"));
        ListeningMasters.Add(master);
    }

    // A master whose SlowPeerTimeout, a third of which a node that connects to it has to introduce itself, lies so far
    // beyond the bound that within the bound only a check of what the node sent ends its connection.
    public static async Task<EngineDatabase> OpenPatientMasterAsync(LatticeSchema schema)
    {
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = schema,
            ListenUri = MasterAndChild.Loopback,
            SlowPeerTimeout = BeyondTheBound,
        };
        var master = (EngineDatabase)LatticeDatabase.Create(options);

        await OpenListeningAsync(master);
        return master;
    }

    public static LatticeDatabaseOptions MasterOptions(LatticeSchema schema, Uri listenUri) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = schema,
        ListenUri = listenUri,
    };

    // A child of the master at the address, with the default open timeout; the open completes when the
    // child has loaded the database, within the bound.
    public static Task<EngineDatabase> OpenChildAsync(Uri masterUri) =>
        OpenChildAsync(ChildOptions(masterUri), new EngineTestInputs());

    public static Task<EngineDatabase> OpenChildAsync(Uri masterUri, EngineTestInputs inputs) =>
        OpenChildAsync(ChildOptions(masterUri), inputs);

    public static Task<EngineDatabase> OpenChildAsync(LatticeDatabaseOptions options, EngineTestInputs inputs) =>
        OpenChildAsync(options, inputs, Bound);

    // A child whose open has the bound given, for a test whose child loads more than an open within the
    // bound of the tests can.
    public static async Task<EngineDatabase> OpenChildAsync(LatticeDatabaseOptions options, EngineTestInputs inputs, TimeSpan bound)
    {
        var child = EngineDatabase.Create(options, inputs);

        await ListenFailure.ExplainChildAsync(BoundedWait.ForAsync(child.OpenAsync().AsTask(), "The open of the child", bound),
            () => ListeningMasters.DescribeAsync(options.MasterUri!));
        return child;
    }

    // The options of a child of the master at the address, with the default open timeout. Its waits for a
    // position have the patience of a test (TestWait); a write it forwards still ends at the default
    // SlowPeerTimeout, 30 s. A test that states what such a timeout does gives its own value.
    public static LatticeDatabaseOptions ChildOptions(Uri masterUri) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = masterUri,
        SynchronizationTimeout = Bound,
    };

    // The options of a child of the master at the address whose waits for a position, among them the wait
    // of a write it forwarded for its application, last beyond the bound of the tests, so that a test that
    // holds a write there for as long as it needs never sees it end by its time.
    public static LatticeDatabaseOptions ChildWaitingBeyondTheBound(Uri masterUri) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = masterUri,
        SynchronizationTimeout = BeyondTheBound,
    };

    // The options of a child of the master at the address, with the open timeout and the memory limit
    // given, null for the default limit, and the patience of a test for its waits for a position, as above.
    public static LatticeDatabaseOptions ChildOptions(Uri masterUri, TimeSpan openTimeout, long? memoryLimit = null) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = masterUri,
        OpenTimeout = openTimeout,
        MemoryLimit = memoryLimit,
        SynchronizationTimeout = Bound,
    };

    // For a child behind a link that gives it no other connection, once it has lost its master, and before a check of its memory
    // or of its clock of delivery, which stands still: waits until the attempt it makes at once has failed. The pause before the
    // next is then the one timer of that clock, and the child holds nothing of a connection.
    public static async Task PausesAsync(EngineDatabase child, ControlledTime childDelivery)
    {
        await child.FollowingTask!.WaitAsync(Bound);
        await Eventually.HoldsAsync(() => childDelivery.LiveTimers == 1 && childDelivery.HasTimerDueIn(new LatticeDatabaseOptions().ShortestReconnectPause),
            $"The child does not pause between two attempts to come back: its clock has {childDelivery.LiveTimers} timers.");
    }

    // For one child, before a check of its memory or of its clock of delivery after a write: waits until the master
    // has the Applied of everything, which the sender sends only after it has released the requests before it, and,
    // given that clock, until the send of the Applied has ended and disarmed its deadline. A live cursor is required
    // because disconnecting also releases the pending bytes.
    public static async Task WaitForAcknowledgementAsync(EngineDatabase master, ControlledTime? childDelivery = null)
    {
        // Right after a load nothing is pending although the child has confirmed nothing.
        await Acknowledged.FirstAsync(master);
        var delivery = master.Parts!.Delivery;
        await Eventually.HoldsAsync(() =>
        {
            lock (delivery.Writes)
            {
                return delivery.CursorCount == 1 && delivery.PendingBytes == 0;
            }
        }, "The master did not receive the acknowledgement from its one child.");

        if (childDelivery is not null)
        {
            await Eventually.HoldsAsync(() => childDelivery.ArmedTimers == 0,
                "A timer of the child's clock of delivery is still armed after the master received its acknowledgement.");
        }
    }
}
